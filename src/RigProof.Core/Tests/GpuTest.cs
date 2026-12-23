using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>Graphics adapters, drivers, displays, a compute stress test and a VRAM memory test.</summary>
public sealed class GpuTest : IHealthTest
{
    public string Id => "gpu";
    public string Title => "Graphics (GPU) & Display";
    public int Weight => 30;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("GPU: reading adapters and drivers");
        var controllers = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_VideoController");
        var adapters = GpuCompute.EnumerateAdapters();

        try
        {
            ReportControllers(result, controllers);
            ReportDisplays(ctx, result, controllers);

            var hardware = adapters.Where(a => !GpuCompute.IsSoftwareAdapter(a.Desc)).Take(2).ToList();
            if (hardware.Count == 0)
            {
                result.AddFinding(Severity.Critical, "No hardware graphics adapter available to Windows",
                    "Only the software renderer was found, which means there is no working graphics driver.",
                    "Install the graphics driver and re-test. If a driver cannot be installed, the GPU may be dead.");
                result.Summary = "No usable GPU driver.";
                return Task.CompletedTask;
            }

            var summaries = new List<string>();
            for (var i = 0; i < hardware.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var (adapter, desc) = hardware[i];
                var name = desc.Description.Trim();
                var vram = ToLong(desc.DedicatedVideoMemory);
                var shared = ToLong(desc.SharedSystemMemory);
                result.AddMetric($"GPU {i + 1}", $"{name} ({Vendor(desc.VendorId)})",
                    vram >= (256L << 20) ? $"{Fmt.Bytes(vram)} dedicated video memory" : $"Integrated, shares system RAM (up to {Fmt.Bytes(shared)})");

                ctx.Progress.Status($"GPU: stress and memory test on {name}");
                var share = 1.0 / hardware.Count;
                var index = i;
                var run = GpuCompute.Run(
                    adapter,
                    vram,
                    ctx.Profile == TestProfile.Quick ? 512L << 20 : ctx.Profile == TestProfile.Standard ? 2L << 30 : 6L << 30,
                    ctx.Settings.GpuSeconds,
                    f => ctx.Progress.Fraction((index + f) * share),
                    ct);
                Interpret(result, name, run);
                summaries.Add(run.Failure is null ? $"{name}: OK" : $"{name}: problem");
                ctx.Progress.Fraction((i + 1) * share);
            }

            result.Summary = string.Join("; ", summaries);
        }
        finally
        {
            foreach (var (adapter, _) in adapters)
            {
                adapter.Dispose();
            }
        }

        return Task.CompletedTask;
    }

    private static void Interpret(ComponentResult result, string name, GpuComputeResult run)
    {
        if (!run.DeviceCreated || (run.Failure is not null && !run.DeviceRemoved && run.Dispatches == 0))
        {
            result.AddFinding(Severity.Info, $"{name} could not be stress tested",
                run.Failure ?? "Direct3D 11 compute is not available.",
                "Old or unsupported GPU, or a driver problem. Install the latest driver and re-run.");
            return;
        }

        if (run.DeviceRemoved)
        {
            result.AddFinding(Severity.Critical, $"{name} crashed during the stress test",
                run.Failure ?? "The graphics driver was reset.",
                "A GPU that crashes under load is unstable or overheating. Do not buy without a fix.");
        }

        result.AddMetric($"{name} compute speed", $"{run.IntGops:0.0} Gops/s integer, {run.FloatGflops:0.0} GFLOPS float", "Relative scale of this tool, useful to compare two machines.");
        result.AddMetric($"{name} compute errors", $"{run.ComputeErrors + run.CpuMismatches}");
        if (run.VramTestedBytes > 0)
        {
            result.AddMetric($"{name} video memory test", $"{Fmt.Bytes(run.VramTestedBytes)} tested, {run.VramErrors} error(s)");
        }

        if (run.Throughput.Length > 1)
        {
            result.Series.Add(new DataSeries($"{name} work done per second", "dispatches/s", run.Throughput));
        }

        if (run.CpuMismatches > 0 || run.ComputeErrors > 0)
        {
            result.AddFinding(Severity.Critical, $"{name} produced wrong calculation results",
                run.CpuMismatches > 0
                    ? $"{run.CpuMismatches} result(s) differed from the CPU's answer."
                    : $"{run.ComputeErrors} value(s) changed between identical runs.",
                "That points to an overheating, defective or badly overclocked GPU. Watch the screen for artifacts.");
        }

        if (run.VramErrors > 0)
        {
            result.AddFinding(Severity.Critical, $"{name} video memory has errors",
                $"{run.VramErrors} wrong value(s) were read back from VRAM.",
                "Faulty video memory shows up as screen artifacts and crashes. Do not buy.");
        }

        if (run.Throughput.Length >= 6)
        {
            var window = Math.Max(2, run.Throughput.Length / 5);
            var early = Median(run.Throughput.Take(window));
            var late = Median(run.Throughput.TakeLast(window));
            if (early > 0 && late / early < 0.80)
            {
                result.AddFinding(Severity.Warning, $"{name} slowed down under load ({late / early * 100:0}% of start speed)",
                    "GPU throughput fell during the test, which usually means heat or a power limit.",
                    "Check fans, dust and the charger wattage. A longer Thorough run shows more.");
            }
        }
    }

    // Vortice exposes sizes as native-sized integers; going through ulong avoids a 32-bit overflow on cards with 4 GB or more.
    private static long ToLong(nuint value) => (long)(ulong)value;

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.OrderBy(v => v).ToArray();
        return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
    }

    private static string Vendor(uint id) => id switch
    {
        0x10DE => "NVIDIA",
        0x1002 or 0x1022 => "AMD",
        0x8086 => "Intel",
        0x5143 => "Qualcomm",
        0x1414 => "Microsoft",
        _ => $"vendor 0x{id:X4}",
    };

    private static void ReportControllers(ComponentResult result, List<System.Management.ManagementObject> controllers)
    {
        foreach (var c in controllers)
        {
            var name = c.Str("Name");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var driverDate = c.Date("DriverDate");
            result.AddMetric($"Driver: {name}", $"{c.Str("DriverVersion")}" + (driverDate is null ? string.Empty : $" ({driverDate.Value:yyyy-MM-dd})"));

            if (name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase) || name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase))
            {
                result.AddFinding(Severity.Warning, "Generic graphics driver in use",
                    $"\"{name}\" is Windows' fallback driver with no 3D acceleration.",
                    "Install the maker's graphics driver. If the GPU then does not show up, it may be faulty.");
                continue;
            }

            var code = c.Long("ConfigManagerErrorCode");
            if (code != 0)
            {
                result.AddFinding(Severity.Warning, $"{name} has a driver error (code {code})",
                    "Device Manager reports a problem with this graphics adapter.", "Reinstall the driver. If it persists, the GPU may be failing.");
            }

            if (driverDate is not null && (DateTime.Now - driverDate.Value).TotalDays > 365 * 3)
            {
                result.AddFinding(Severity.Info, $"Old graphics driver for {name}", $"The driver dates from {driverDate.Value:yyyy-MM}.", "Update it before judging performance or stability.");
            }
        }
    }

    private static void ReportDisplays(TestContext ctx, ComponentResult result, List<System.Management.ManagementObject> controllers)
    {
        var ids = Wmi.Query(Wmi.RootWmi, "SELECT * FROM WmiMonitorID");
        var sizes = Wmi.Query(Wmi.RootWmi, "SELECT * FROM WmiMonitorBasicDisplayParams");
        var active = controllers.FirstOrDefault(c => c.Long("CurrentHorizontalResolution") > 0);

        var index = 1;
        foreach (var m in ids)
        {
            var maker = Decode(m.TryGet("ManufacturerName") as ushort[]);
            var model = Decode(m.TryGet("UserFriendlyName") as ushort[]);
            if (model.Length == 0)
            {
                model = Decode(m.TryGet("ProductCodeID") as ushort[]);
            }

            var year = m.Long("YearOfManufacture");
            var size = sizes.FirstOrDefault(s => s.Str("InstanceName") == m.Str("InstanceName"));
            var diagonal = size is null ? 0 : Math.Sqrt(Math.Pow(size.Long("MaxHorizontalImageSize"), 2) + Math.Pow(size.Long("MaxVerticalImageSize"), 2)) / 2.54;
            var text = $"{maker} {model}".Trim();
            if (year > 1990)
            {
                text += $", made {year}";
            }

            if (diagonal > 5)
            {
                text += $", about {diagonal:0.#} in";
            }

            result.AddMetric($"Display {index++}", text);
        }

        if (active is not null)
        {
            result.AddMetric("Current resolution", $"{active.Long("CurrentHorizontalResolution")} x {active.Long("CurrentVerticalResolution")} at {active.Long("CurrentRefreshRate")} Hz");
        }

        if (ids.Count == 0 && ctx.Machine.IsLaptop)
        {
            result.AddFinding(Severity.Info, "No display information available", "Windows did not report monitor details for the laptop screen.",
                "Check the screen manually with the Screen test tool: look for dead pixels, bleeding, scratches and flicker.");
        }
    }

    private static string Decode(ushort[]? chars)
        => chars is null ? string.Empty : new string(chars.TakeWhile(c => c != 0).Select(c => (char)c).ToArray()).Trim();
}
