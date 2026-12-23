using System.Diagnostics;
using RigProof.Core.Models;
using RigProof.Core.Tests;

namespace RigProof.Core.Runner;

/// <summary>Events the UI subscribes to. Raised on a worker thread.</summary>
public sealed class RunnerEvents
{
    public Action<ComponentResult>? ComponentStarted { get; init; }
    public Action<ComponentResult>? ComponentFinished { get; init; }
    /// <summary>Overall progress 0..1 and a status line.</summary>
    public Action<double, string>? Progress { get; init; }
}

/// <summary>
/// Runs tests one after another (never in parallel, so benchmarks do not disturb each other) and
/// turns any unexpected exception into an <see cref="ComponentStatus.Error"/> result.
/// </summary>
public sealed class TestRunner
{
    private readonly IReadOnlyList<IHealthTest> _tests;

    public TestRunner(IReadOnlyList<IHealthTest> tests) => _tests = tests;

    public static TestRunner CreateDefault() => new(DefaultTests.Create());

    public IReadOnlyList<IHealthTest> Tests => _tests;

    public async Task<Report> RunAsync(
        TestProfile profile,
        bool allowInternet,
        RunnerEvents? events,
        CancellationToken cancellationToken)
    {
        var overall = Stopwatch.StartNew();
        var totalWeight = Math.Max(1, _tests.Sum(t => t.Weight));
        var doneWeight = 0;
        var current = 0;
        string currentStatus = string.Empty;
        double currentFraction = 0;

        void Publish()
        {
            var test = current < _tests.Count ? _tests[current] : null;
            var within = test is null ? 0 : test.Weight * Math.Clamp(currentFraction, 0, 1);
            events?.Progress?.Invoke((doneWeight + within) / totalWeight, currentStatus);
        }

        var progress = new CallbackProgress(
            s => { currentStatus = s; Publish(); },
            f => { currentFraction = f; Publish(); });

        var context = new TestContext(profile, progress, allowInternet);
        var report = new Report
        {
            StartedAt = DateTimeOffset.Now,
            Profile = profile,
            Machine = context.Machine,
            ToolVersion = typeof(TestRunner).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
        };
        context.Machine.IsElevated = context.IsElevated;

        foreach (var test in _tests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = new ComponentResult { Id = test.Id, Title = test.Title, Status = ComponentStatus.Running };
            report.Components.Add(result);
            currentFraction = 0;
            currentStatus = $"Testing {test.Title}";
            events?.ComponentStarted?.Invoke(result);
            Publish();

            var sw = Stopwatch.StartNew();
            try
            {
                await Task.Run(() => test.RunAsync(context, result, cancellationToken), cancellationToken).ConfigureAwait(false);
                result.Conclude();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                result.Status = ComponentStatus.Error;
                result.Summary = "The test could not complete.";
                result.AddFinding(
                    Severity.Info,
                    $"{test.Title} test hit an internal error",
                    $"{ex.GetType().Name}: {ex.Message} ({FirstFrame(ex)})",
                    "This is a problem in the tester, not necessarily the hardware. Re-run, and report it if it repeats.");
            }
            finally
            {
                sw.Stop();
                result.Duration = sw.Elapsed;
            }

            doneWeight += test.Weight;
            current++;
            currentFraction = 0;
            events?.ComponentFinished?.Invoke(result);
            Publish();
        }

        overall.Stop();
        report.Duration = overall.Elapsed;
        events?.Progress?.Invoke(1.0, "Done");
        return report;
    }

    private static string FirstFrame(Exception ex)
        => ex.StackTrace?.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? "no stack";

    private sealed class CallbackProgress : ITestProgress
    {
        private readonly Action<string> _status;
        private readonly Action<double> _fraction;

        public CallbackProgress(Action<string> status, Action<double> fraction)
        {
            _status = status;
            _fraction = fraction;
        }

        public void Status(string message) => _status(message);
        public void Fraction(double value) => _fraction(value);
    }
}
