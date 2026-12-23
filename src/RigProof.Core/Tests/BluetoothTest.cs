using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Radios;

namespace RigProof.Core.Tests;

/// <summary>
/// Detects a Bluetooth adapter, checks it is switched on, and proves the radio and antenna work by
/// listening for nearby Bluetooth Low Energy devices (phones, earbuds, watches, TVs).
/// </summary>
public sealed class BluetoothTest : IHealthTest
{
    public string Id => "bluetooth";
    public string Title => "Bluetooth";
    public int Weight => 10;

    public async Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Bluetooth: looking for the adapter");

        var pnp = Wmi.Query(Wmi.Cimv2, "SELECT Name, ConfigManagerErrorCode, PNPDeviceID FROM Win32_PnPEntity WHERE PNPClass = 'Bluetooth'");
        var adapters = pnp.Where(p => !p.Str("PNPDeviceID").StartsWith("BTH\\", StringComparison.OrdinalIgnoreCase)
                                       && !p.Str("PNPDeviceID").StartsWith("BTHENUM", StringComparison.OrdinalIgnoreCase)
                                       && !p.Str("PNPDeviceID").StartsWith("BTHLE", StringComparison.OrdinalIgnoreCase)).ToList();

        Radio? radio = null;
        try
        {
            var access = await Radio.RequestAccessAsync().AsTask(ct).ConfigureAwait(false);
            if (access == RadioAccessStatus.Allowed)
            {
                var radios = await Radio.GetRadiosAsync().AsTask(ct).ConfigureAwait(false);
                radio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            // Fall through to the device-manager based result.
        }

        if (radio is null && adapters.Count == 0)
        {
            result.Status = ComponentStatus.NotPresent;
            result.Summary = "No Bluetooth adapter found.";
            if (ctx.Machine.IsLaptop)
            {
                result.AddFinding(Severity.Info, "No Bluetooth on a laptop", "Almost all laptops sold in recent years have Bluetooth.",
                    "It may be disabled in BIOS, missing its driver, or the combo Wi-Fi card may have been swapped for a Wi-Fi-only one.");
            }

            return;
        }

        var name = adapters.FirstOrDefault()?.Str("Name") ?? radio?.Name ?? "Bluetooth adapter";
        result.AddMetric("Adapter", name);

        var bad = adapters.FirstOrDefault(a => a.Long("ConfigManagerErrorCode") is not (0 or 22));
        if (bad is not null)
        {
            result.AddFinding(Severity.Warning, "Bluetooth driver problem", $"{bad.Str("Name")} reports error code {bad.Long("ConfigManagerErrorCode")}.",
                "Install the Bluetooth driver from the maker's site, then test again.");
        }

        if (radio is null)
        {
            result.Status = ComponentStatus.Skipped;
            result.Summary = "Adapter listed but Windows cannot use it.";
            return;
        }

        result.AddMetric("Radio state", radio.State.ToString());
        if (radio.State != RadioState.On)
        {
            result.Status = ComponentStatus.Skipped;
            result.Summary = "Bluetooth is switched off, so it was not tested.";
            result.AddFinding(Severity.Info, "Bluetooth is switched off",
                "The radio is off, so the scan test could not run.", "Turn Bluetooth on in Windows (or release the airplane mode or hardware switch) and re-run.");
            return;
        }

        ctx.Progress.Status("Bluetooth: scanning for nearby devices");
        var seen = await Scan(ctx.Settings.BluetoothScanSeconds, ctx, ct).ConfigureAwait(false);
        result.AddMetric("Nearby devices heard", seen.Count.ToString());
        if (seen.Count > 0)
        {
            result.AddMetric("Strongest signal", $"{seen.Values.Max()} dBm", "Closer to 0 is stronger. About -40 is very near, -90 is far.");
        }

        if (seen.Count == 0)
        {
            result.AddFinding(Severity.Warning, "Bluetooth heard nothing nearby",
                $"A {ctx.Settings.BluetoothScanSeconds} second scan found no Bluetooth Low Energy devices.",
                "In a room with phones or earbuds this suggests a disconnected antenna or a weak radio. Hold a phone with Bluetooth on right next to the laptop and run again.");
        }
        else if (seen.Values.Max() < -85)
        {
            result.AddFinding(Severity.Warning, "Bluetooth reception is very weak",
                $"The strongest device was only {seen.Values.Max()} dBm.", "Could be a loose or missing antenna lead. Test with a phone placed next to the machine.");
        }

        result.Summary = seen.Count == 0 ? "Present, but heard no devices." : $"Working, heard {seen.Count} nearby device(s).";
    }

    private static async Task<Dictionary<ulong, int>> Scan(int seconds, TestContext ctx, CancellationToken ct)
    {
        var seen = new Dictionary<ulong, int>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, e) =>
        {
            lock (seen)
            {
                seen[e.BluetoothAddress] = e.RawSignalStrengthInDBm;
            }
        };

        watcher.Start();
        try
        {
            for (var i = 0; i < seconds * 4; i++)
            {
                await Task.Delay(250, ct).ConfigureAwait(false);
                ctx.Progress.Fraction((i + 1) / (seconds * 4.0));
            }
        }
        finally
        {
            watcher.Stop();
        }

        lock (seen)
        {
            return new Dictionary<ulong, int>(seen);
        }
    }
}
