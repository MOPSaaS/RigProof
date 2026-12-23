using RigProof.Core.Models;
using RigProof.Core.Runner;
using RigProof.Core.Tests;

namespace RigProof.Core.Tests.Unit;

public class EngineTests
{
    private sealed class FakeTest : IHealthTest
    {
        private readonly Func<ComponentResult, CancellationToken, Task> _body;

        public FakeTest(string id, Func<ComponentResult, CancellationToken, Task> body)
        {
            Id = id;
            Title = id;
            _body = body;
        }

        public string Id { get; }
        public string Title { get; }
        public int Weight => 10;
        public Task RunAsync(Runner.TestContext context, ComponentResult result, CancellationToken ct) => _body(result, ct);
    }

    [Fact]
    public async Task Runner_TurnsExceptionsIntoErrorResultsAndKeepsGoing()
    {
        var runner = new TestRunner(new IHealthTest[]
        {
            new FakeTest("boom", (_, _) => throw new InvalidOperationException("kaput")),
            new FakeTest("ok", (r, _) => { r.AddMetric("x", "1"); return Task.CompletedTask; }),
        });

        var report = await runner.RunAsync(TestProfile.Quick, false, null, CancellationToken.None);

        Assert.Equal(ComponentStatus.Error, report.Components[0].Status);
        Assert.Contains(report.Components[0].Findings, f => f.Detail.Contains("kaput"));
        Assert.Equal(ComponentStatus.Pass, report.Components[1].Status);
    }

    [Fact]
    public async Task Runner_PropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        var runner = new TestRunner(new IHealthTest[]
        {
            new FakeTest("slow", async (_, ct) => { cts.Cancel(); await Task.Delay(5000, ct); }),
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(TestProfile.Quick, false, null, cts.Token));
    }

    [Fact]
    public async Task Runner_ReportsMonotonicProgressEndingAtOne()
    {
        var seen = new List<double>();
        var runner = new TestRunner(new IHealthTest[]
        {
            new FakeTest("a", (_, _) => Task.CompletedTask),
            new FakeTest("b", (_, _) => Task.CompletedTask),
        });

        await runner.RunAsync(TestProfile.Quick, false, new RunnerEvents { Progress = (f, _) => seen.Add(f) }, CancellationToken.None);

        Assert.Equal(1.0, seen[^1]);
        Assert.Equal(seen.OrderBy(x => x), seen);
    }

    [Fact]
    public void DefaultTests_HaveUniqueIds()
    {
        var ids = DefaultTests.Create().Select(t => t.Id).ToList();
        Assert.Equal(ids.Count, ids.Distinct().Count());
    }

    [Fact]
    public void Profiles_GrowFromQuickToThorough()
    {
        var quick = ProfileSettings.For(TestProfile.Quick);
        var standard = ProfileSettings.For(TestProfile.Standard);
        var thorough = ProfileSettings.For(TestProfile.Thorough);

        Assert.True(quick.CpuStressSeconds < standard.CpuStressSeconds && standard.CpuStressSeconds < thorough.CpuStressSeconds);
        Assert.True(quick.MemoryPasses < standard.MemoryPasses && standard.MemoryPasses < thorough.MemoryPasses);
        Assert.True(quick.StorageFileBytes < standard.StorageFileBytes && standard.StorageFileBytes < thorough.StorageFileBytes);
    }

    [Fact]
    public void CpuKernel_IsDeterministicAndSeedSensitive()
    {
        var a = CpuKernel.Run(0x1234ABCD);
        Assert.Equal(a, CpuKernel.Run(0x1234ABCD));
        Assert.NotEqual(a, CpuKernel.Run(0xDEADBEEF));
    }
}
