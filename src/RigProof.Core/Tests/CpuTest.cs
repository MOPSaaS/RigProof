using System.Diagnostics;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// CPU benchmark and sustained stress. Detects slow cores, thermal throttling, overheating and
/// computation errors (which a failing or badly overclocked CPU produces).
/// </summary>
public sealed class CpuTest : IHealthTest
{
    private const double ThermalAbortCelsius = 100.0;
    private static readonly ulong[] Seeds = { 0x1234ABCDUL, 0xDEADBEEFUL, 0x0F0F0F0F5A5AUL, 0xC0FFEE123UL };

    public string Id => "cpu";
    public string Title => "CPU";
    public int Weight => 70;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        var info = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_Processor");
        var first = info.FirstOrDefault();
        var name = Clean(first?.Str("Name") ?? "Unknown CPU");
        var logical = Environment.ProcessorCount;
        var physical = (int)info.Sum(p => p.Long("NumberOfCores"));
        if (physical <= 0)
        {
            physical = logical;
        }

        var baseMhz = first?.Long("MaxClockSpeed") ?? 0;

        result.AddMetric("Processor", name);
        result.AddMetric("Cores / threads", $"{physical} / {logical}");
        if (baseMhz > 0)
        {
            result.AddMetric("Base clock", $"{baseMhz / 1000.0:0.00} GHz");
        }

        var l3 = first?.Long("L3CacheSize") ?? 0;
        if (l3 > 0)
        {
            result.AddMetric("L3 cache", $"{l3 / 1024.0:0.#} MB");
        }

        var s = ctx.Settings;
        var expected = Seeds.Select(CpuKernel.Run).ToArray();

        // Phase 1: idle temperature baseline.
        ctx.Progress.Status("CPU: reading idle temperature");
        ctx.Progress.Fraction(0.02);
        ctx.Thermal.Reset();
        for (var i = 0; i < 3; i++)
        {
            ctx.Thermal.Sample();
            ct.WaitHandle.WaitOne(300);
            ct.ThrowIfCancellationRequested();
        }

        var idleTemp = ctx.Thermal.Peak;

        // Phase 2: single and multi-thread benchmark.
        ctx.Progress.Status("CPU: single-thread benchmark");
        var single = Burn(1, s.CpuBenchSeconds, expected, ct, null);
        ctx.Progress.Fraction(0.1);
        ctx.Progress.Status("CPU: multi-thread benchmark");
        var multi = Burn(logical, s.CpuBenchSeconds, expected, ct, null);
        ctx.Progress.Fraction(0.2);

        var singlePts = single.KernelsPerSecond;
        var multiPts = multi.KernelsPerSecond;
        result.AddMetric("Single-thread score", $"{singlePts:0} pts", "Relative scale of this tool. Compare machines tested with the same version.");
        result.AddMetric("Multi-thread score", $"{multiPts:0} pts");
        var scaling = singlePts > 0 ? multiPts / singlePts : 0;
        result.AddMetric("Multi-core scaling", $"{scaling:0.0}x single-thread", $"{physical} physical cores");

        long errors = single.Errors + multi.Errors;

        // Phase 3: sustained stress with monitoring.
        ctx.Progress.Status("CPU: sustained stress test");
        ctx.Thermal.Reset();
        var perf = new ClockSampler();
        var timeline = new List<double>();
        var clocks = new List<double>();
        var temps = new List<double>();
        var abortedForHeat = false;

        var stress = Burn(logical, s.CpuStressSeconds, expected, ct, (second, delta) =>
        {
            timeline.Add(delta);
            var freq = perf.ReadMhz(baseMhz);
            if (freq is not null)
            {
                clocks.Add(freq.Value);
            }

            var t = ctx.Thermal.Sample();
            if (t is not null)
            {
                temps.Add(t.Value);
            }

            ctx.Progress.Fraction(0.2 + 0.8 * second / Math.Max(1, s.CpuStressSeconds));
            if (t is >= ThermalAbortCelsius)
            {
                abortedForHeat = true;
                return false;
            }

            return true;
        });
        errors += stress.Errors;

        Analyse(result, ctx, timeline, clocks, temps, idleTemp, baseMhz, errors, abortedForHeat, scaling, physical, stress.KernelsPerSecond);
        result.Summary = $"{name}: {singlePts:0} / {multiPts:0} pts (single / multi)";
        return Task.CompletedTask;
    }

    private static void Analyse(
        ComponentResult result,
        TestContext ctx,
        List<double> timeline,
        List<double> clocks,
        List<double> temps,
        double? idleTemp,
        long baseMhz,
        long errors,
        bool abortedForHeat,
        double scaling,
        int physical,
        double stressRate)
    {
        result.AddMetric("Sustained all-core score", $"{stressRate:0} pts");
        result.AddMetric("Calculation errors", errors.ToString());

        if (errors > 0)
        {
            result.AddFinding(
                Severity.Critical,
                $"CPU produced {errors} wrong calculation result(s)",
                "A fixed workload returned different answers on repeat. A healthy CPU never does that.",
                "This means an unstable, overclocked or failing CPU (or very bad cooling or power). Do not buy without a repair guarantee.");
        }

        if (timeline.Count >= 6)
        {
            var window = Math.Max(3, timeline.Count / 5);
            var early = Median(timeline.Skip(2).Take(window));
            var late = Median(timeline.TakeLast(window));
            var ratio = early > 0 ? late / early : 1;
            result.AddMetric("Speed held under load", $"{ratio * 100:0}% of early speed", "End of stress test compared to the start.");
            result.Series.Add(new DataSeries("CPU throughput under load", "kernels/s", timeline.ToArray()));

            // Throughput can dip because the CPU slowed itself down (throttling) or because other programs
            // took CPU time. A steady clock with a dip points at the second cause.
            var clockHeld = false;
            if (clocks.Count >= 6)
            {
                var clockEarly = Median(clocks.Take(window));
                var clockLate = Median(clocks.TakeLast(window));
                clockHeld = clockEarly > 0 && clockLate / clockEarly >= 0.95;
            }

            var hot = temps.Count > 0 && ctx.Thermal.IsLive && temps.Max() >= 90;
            if (ratio < 0.85 && clockHeld && !hot)
            {
                result.AddFinding(Severity.Info, $"Speed dipped {100 - ratio * 100:0}% but the CPU clock held steady",
                    "That points to other programs using the CPU during the test, not to overheating.",
                    "Close other apps and run again. If the dip comes back, treat it as a possible problem.");
            }
            else if (ratio < 0.65)
            {
                result.AddFinding(Severity.Critical, $"Severe CPU throttling (lost {100 - ratio * 100:0}% speed)",
                    "Under sustained load the CPU slowed down a lot, which means heat or power could not be sustained.",
                    "Typical causes: dried thermal paste, clogged fan or heatsink, failing fan, weak charger. Often fixable by cleaning and repasting.");
            }
            else if (ratio < 0.85)
            {
                result.AddFinding(Severity.Warning, $"CPU throttles under load (lost {100 - ratio * 100:0}% speed)",
                    "Performance dropped during the stress test.",
                    "Could be thin laptop cooling by design or neglected cooling. A longer Thorough run shows how bad it gets when fully heat-soaked.");
            }
        }

        if (clocks.Count > 0)
        {
            var avgMhz = clocks.Average();
            result.AddMetric("Average clock under load", $"{avgMhz / 1000.0:0.00} GHz");
            result.Series.Add(new DataSeries("CPU clock under load", "MHz", clocks.ToArray()));
            var floor = ctx.Machine.IsLaptop ? 0.55 : 0.70;
            if (baseMhz > 0 && avgMhz < baseMhz * floor)
            {
                result.AddFinding(Severity.Warning, "CPU cannot hold its base clock speed",
                    $"Average clock was {avgMhz / 1000.0:0.00} GHz against a {baseMhz / 1000.0:0.00} GHz base.",
                    "Usually thermal or power limiting. Check the charger wattage, power plan and cooling.");
            }
        }

        if (ctx.Thermal.IsLive && temps.Count > 0)
        {
            var peak = temps.Max();
            result.AddMetric("Peak temperature (ACPI zone)", $"{peak:0} C", "Board or package sensor. Not the exact CPU die temperature.");
            result.Series.Add(new DataSeries("Temperature under load", "C", temps.ToArray()));
            if (peak >= 95)
            {
                result.AddFinding(Severity.Critical, $"CPU area reached {peak:0} C", "Dangerously hot under a sustained load.",
                    "Cooling is not coping. Expect throttling, noise and a shorter life.");
            }
            else if (peak >= 85)
            {
                result.AddFinding(Severity.Warning, $"CPU area reached {peak:0} C", "Quite hot for a 40 second test.",
                    "Normal for some thin laptops, but a desktop at this level needs a cooling check.");
            }

            if (idleTemp is >= 70 && ctx.Thermal.SampleCount > 0)
            {
                result.AddFinding(Severity.Warning, $"CPU idles hot ({idleTemp:0} C)", "The temperature was already high before the test began.",
                    "Check for background load, a stuck fan or poor thermal contact.");
            }
        }
        else
        {
            result.AddMetric("Temperature", "Sensor not available", "Windows does not expose a live CPU temperature on this machine.");
            result.AddFinding(Severity.Info, "No CPU temperature reading",
                "This PC does not publish a live temperature to Windows, so heat cannot be measured directly.",
                "Throttling, shown above as lost speed, is the best indirect sign of cooling trouble. Also feel the exhaust air and listen to the fan.");
        }

        if (abortedForHeat)
        {
            result.AddFinding(Severity.Critical, "Stress test stopped early for safety",
                $"The temperature hit {ThermalAbortCelsius:0} C so the test was halted to protect the hardware.",
                "That is a clear cooling fault. Do not buy without a fix or a big discount.");
        }

        if (scaling > 0 && scaling < physical * 0.55)
        {
            result.AddFinding(Severity.Warning, "Multi-core speed is low for the core count",
                $"All cores together only reached {scaling:0.0}x one core, where about {physical * 0.7:0}x or more is expected.",
                "Can be background load, a power limit or throttling. Close other apps and re-run.");
        }
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static string Clean(string s) => System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();

    private readonly record struct BurnResult(double KernelsPerSecond, long Errors);

    /// <summary>
    /// Runs the kernel on <paramref name="threads"/> workers for <paramref name="seconds"/>. Calls
    /// <paramref name="onSecond"/> once per second with the kernels completed in that second; return false to stop early.
    /// </summary>
    private static BurnResult Burn(int threads, int seconds, ulong[] expected, CancellationToken ct, Func<int, double, bool>? onSecond)
    {
        long completed = 0;
        long errors = 0;
        var stop = false;

        var workers = new Thread[threads];
        for (var t = 0; t < threads; t++)
        {
            var offset = t;
            workers[t] = new Thread(() =>
            {
                var i = offset;
                long localDone = 0;
                while (!Volatile.Read(ref stop))
                {
                    var idx = i++ % Seeds.Length;
                    if (CpuKernel.Run(Seeds[idx]) != expected[idx])
                    {
                        Interlocked.Increment(ref errors);
                    }

                    if (++localDone == 16)
                    {
                        Interlocked.Add(ref completed, localDone);
                        localDone = 0;
                    }
                }

                Interlocked.Add(ref completed, localDone);
            })
            {
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
                Name = $"RigProof-cpu-{t}",
            };
        }

        var clock = Stopwatch.StartNew();
        foreach (var w in workers)
        {
            w.Start();
        }

        long lastCount = 0;
        var elapsedSeconds = 0;
        try
        {
            while (elapsedSeconds < seconds)
            {
                var target = TimeSpan.FromSeconds(elapsedSeconds + 1);
                var wait = target - clock.Elapsed;
                if (wait > TimeSpan.Zero)
                {
                    ct.WaitHandle.WaitOne(wait);
                }

                ct.ThrowIfCancellationRequested();
                elapsedSeconds++;
                var now = Interlocked.Read(ref completed);
                var keepGoing = onSecond?.Invoke(elapsedSeconds, now - lastCount) ?? true;
                lastCount = now;
                if (!keepGoing)
                {
                    break;
                }
            }
        }
        finally
        {
            Volatile.Write(ref stop, true);
            foreach (var w in workers)
            {
                w.Join();
            }
        }

        clock.Stop();
        var total = Interlocked.Read(ref completed);
        return new BurnResult(total / Math.Max(0.001, clock.Elapsed.TotalSeconds), Interlocked.Read(ref errors));
    }

    /// <summary>Reads "% Processor Performance" so the live clock can be derived from the base clock.</summary>
    private sealed class ClockSampler
    {
        private System.Diagnostics.PerformanceCounter? _counter;
        private bool _failed;

        public double? ReadMhz(long baseMhz)
        {
            if (_failed || baseMhz <= 0)
            {
                return null;
            }

            try
            {
                _counter ??= new System.Diagnostics.PerformanceCounter("Processor Information", "% Processor Performance", "_Total", readOnly: true);
                var pct = _counter.NextValue();
                return pct > 0 ? pct / 100.0 * baseMhz : null;
            }
            catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _failed = true;
                return null;
            }
        }
    }
}
