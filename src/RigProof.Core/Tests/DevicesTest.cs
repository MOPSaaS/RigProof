using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>Device Manager health: devices with driver errors, and which built-in peripherals exist.</summary>
public sealed class DevicesTest : IHealthTest
{
    public string Id => "devices";
    public string Title => "Devices & Drivers";
    public int Weight => 4;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Scanning Device Manager");
        var devices = Wmi.Query(Wmi.Cimv2, "SELECT Name, PNPClass, ConfigManagerErrorCode, DeviceID FROM Win32_PnPEntity");
        ct.ThrowIfCancellationRequested();

        if (devices.Count == 0)
        {
            result.Status = ComponentStatus.Skipped;
            result.Summary = "Device list was not available.";
            return Task.CompletedTask;
        }

        result.AddMetric("Devices enumerated", devices.Count.ToString());

        var problems = devices
            .Select(d => (Name: d.Str("Name"), Class: d.Str("PNPClass"), Code: (int)d.Long("ConfigManagerErrorCode")))
            .Where(d => d.Code != 0 && d.Code != 45)
            .ToList();

        foreach (var p in problems.Take(12))
        {
            var name = string.IsNullOrWhiteSpace(p.Name) ? "Unknown device" : p.Name;
            if (p.Code == 22)
            {
                result.AddFinding(Severity.Info, $"Disabled device: {name}", "Device Manager shows this device as disabled.",
                    "If this is the Wi-Fi, Bluetooth or camera, check whether the seller disabled it on purpose.");
                continue;
            }

            result.AddFinding(
                Severity.Warning,
                $"Driver problem: {name}",
                $"Device Manager reports error code {p.Code} ({Describe(p.Code)}) for a device in the \"{(p.Class.Length == 0 ? "Other" : p.Class)}\" class.",
                p.Code is 28 or 24
                    ? "Usually just a missing driver. Install it from the maker's site and test again."
                    : "May be a faulty or disconnected component. Test that part carefully.");
        }

        if (problems.Count > 12)
        {
            result.AddFinding(Severity.Info, $"{problems.Count - 12} more devices have problems", "Only the first 12 are listed.");
        }

        var all = devices.Select(d => (Name: d.Str("Name"), Class: d.Str("PNPClass"))).ToList();
        ReportPeripheral(result, all, "Webcam", d => d.Class is "Camera" or "Image" || Has(d.Name, "camera", "webcam"));
        ReportPeripheral(result, all, "Fingerprint reader", d => d.Class == "Biometric" || Has(d.Name, "fingerprint"));
        ReportPeripheral(result, all, "Touchscreen", d => Has(d.Name, "touch screen"));
        ReportPeripheral(result, all, "Memory card reader", d => Has(d.Name, "card reader", "sd host"));

        if (ctx.Machine.IsLaptop && !all.Any(d => d.Class is "Camera" or "Image" || Has(d.Name, "camera", "webcam")))
        {
            result.AddFinding(
                Severity.Info,
                "No webcam detected",
                "Windows did not find a camera on this laptop.",
                "Check for a physical privacy switch or a BIOS setting that disables it. If the model should have one, it may be faulty.");
        }

        result.Summary = problems.Count == 0 ? "No driver or device errors." : $"{problems.Count} device problem(s) found.";
        return Task.CompletedTask;
    }

    private static bool Has(string name, params string[] needles)
        => needles.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static void ReportPeripheral(
        ComponentResult result,
        List<(string Name, string Class)> all,
        string label,
        Func<(string Name, string Class), bool> match)
    {
        var found = all.Where(match).Select(d => d.Name).Distinct().Take(2).ToList();
        result.AddMetric(label, found.Count == 0 ? "Not detected" : string.Join(", ", found));
    }

    private static string Describe(int code) => code switch
    {
        1 => "not configured correctly",
        3 => "driver may be corrupted or the system is low on memory",
        10 => "device cannot start",
        12 => "resource conflict",
        14 => "needs a restart",
        18 => "drivers need reinstalling",
        19 => "registry problem",
        21 => "being removed",
        24 => "device not present or not working properly",
        28 => "drivers not installed",
        31 => "Windows cannot load the driver",
        32 => "driver disabled",
        37 => "driver failed to initialise",
        38 => "driver cannot load",
        39 => "driver corrupted or missing",
        40 => "service key missing",
        41 => "loaded but device not found",
        43 => "Windows stopped the device because it reported problems",
        48 => "driver blocked",
        52 => "driver signature cannot be verified",
        _ => "see Device Manager",
    };
}
