using System.Net.NetworkInformation;
using RigProof.Core.Infrastructure;
using RigProof.Core.Interop;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>Wi-Fi adapter presence, driver, radio state, how many networks it can hear, and link quality.</summary>
public sealed class WifiTest : IHealthTest
{
    public string Id => "wifi";
    public string Title => "Wi-Fi";
    public int Weight => 10;

    public async Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Wi-Fi: finding the adapter");
        var nics = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.NetworkInterfaceType == NetworkInterfaceType.Wireless80211).ToList();

        using var api = WlanApi.TryOpen();
        var interfaces = api?.Interfaces() ?? new List<WifiInterface>();

        if (nics.Count == 0 && interfaces.Count == 0)
        {
            result.Status = ComponentStatus.NotPresent;
            result.Summary = "No Wi-Fi adapter found.";
            if (ctx.Machine.IsLaptop)
            {
                result.AddFinding(Severity.Warning, "No Wi-Fi adapter in a laptop",
                    "Windows lists no wireless adapter.",
                    "It may be disabled in BIOS or missing its driver, or the Wi-Fi card may have been removed. Check before paying.");
            }

            return;
        }

        var primary = interfaces.FirstOrDefault();
        var name = primary?.Description ?? nics.First().Description;
        result.AddMetric("Adapter", name);
        var driver = Wmi.Query(Wmi.Cimv2, $"SELECT DriverVersion, DriverDate FROM Win32_PnPSignedDriver WHERE DeviceName = '{name.Replace("'", "''")}'").FirstOrDefault();
        if (driver is not null)
        {
            var date = driver.Date("DriverDate");
            result.AddMetric("Driver", $"{driver.Str("DriverVersion")}" + (date is null ? string.Empty : $" ({date.Value:yyyy-MM-dd})"));
        }

        if (api is null || primary is null)
        {
            result.Status = ComponentStatus.Skipped;
            result.Summary = "Adapter present but the Windows Wi-Fi service is not running.";
            result.AddFinding(Severity.Warning, "Wi-Fi service is not available",
                "The adapter exists but Windows' WLAN AutoConfig service is not answering.",
                "Start the service or install the driver, then run again.");
            return;
        }

        ctx.Progress.Status("Wi-Fi: scanning for networks");
        ctx.Progress.Fraction(0.2);
        var scanResult = api.Scan(primary.Id);
        for (var i = 0; i < 8; i++)
        {
            await Task.Delay(500, ct).ConfigureAwait(false);
            ctx.Progress.Fraction(0.2 + 0.7 * (i + 1) / 8.0);
        }

        var networks = api.VisibleNetworks(primary.Id);
        var connection = api.CurrentConnection(primary.Id);

        if (scanResult == 5 && networks.Count == 0)
        {
            result.Status = ComponentStatus.Skipped;
            result.Summary = "Windows blocked the scan (location permission).";
            result.AddFinding(Severity.Info, "Wi-Fi scan was blocked by Windows privacy settings",
                "Newer Windows versions only let apps scan for Wi-Fi when Location is switched on.",
                "Turn on Settings > Privacy > Location (and allow desktop apps), then re-run.");
            return;
        }

        var unique = networks.GroupBy(n => n.Ssid).Select(g => g.OrderByDescending(n => n.RssiDbm).First()).ToList();
        result.AddMetric("Networks heard", $"{unique.Count} ({networks.Count} access points)");
        if (networks.Count > 0)
        {
            var strongest = networks.Max(n => n.RssiDbm);
            var ghz5 = networks.Count(n => n.FrequencyGhz >= 4.9);
            var ghz24 = networks.Count(n => n.FrequencyGhz < 4.9);
            result.AddMetric("Strongest signal", $"{strongest} dBm", "Closer to 0 is stronger.");
            result.AddMetric("Bands heard", $"2.4 GHz: {ghz24}, 5/6 GHz: {ghz5}");

            if (ghz5 == 0 && networks.Count >= 6)
            {
                result.AddFinding(Severity.Info, "No 5 GHz networks heard",
                    $"{networks.Count} access points were found, all on 2.4 GHz.",
                    "Either nothing nearby uses 5 GHz or this adapter is 2.4 GHz only (old or cheap). Test next to a modern router.");
            }

            if (strongest < -75)
            {
                result.AddFinding(Severity.Warning, "Weak Wi-Fi reception",
                    $"Even the strongest network was only {strongest} dBm.",
                    "If you are not far from a router, an antenna lead may be unplugged, which is common after a careless repair.");
            }
        }
        else
        {
            result.AddFinding(Severity.Warning, "Wi-Fi found no networks",
                "The adapter scanned but did not hear any access point.",
                "In a place with Wi-Fi this points to a disconnected antenna or a faulty card. Check Wi-Fi is switched on.");
        }

        if (connection is not null)
        {
            result.AddMetric("Connection", "Connected");
            result.AddMetric("Standard", WlanApi.PhyName(connection.PhyType));
            result.AddMetric("Signal quality", $"{connection.SignalPercent}%");
            result.AddMetric("Link speed", $"{connection.RxKbps / 1000} Mbps down, {connection.TxKbps / 1000} Mbps up");

            if (connection.PhyType is >= 4 and < 7)
            {
                result.AddFinding(Severity.Info, "Very old Wi-Fi standard", $"The adapter connected using {WlanApi.PhyName(connection.PhyType)}.", "It will feel slow on modern networks.");
            }

            if (connection.SignalPercent >= 75 && connection.RxKbps is > 0 and < 50_000)
            {
                result.AddFinding(Severity.Info, "Low Wi-Fi link speed for a strong signal",
                    $"Linked at only {connection.RxKbps / 1000} Mbps despite a {connection.SignalPercent}% signal.",
                    "Can be an old adapter, a single antenna, or a congested network.");
            }
        }
        else
        {
            result.AddMetric("Connection", "Not connected");
        }

        result.Summary = $"{name}: {unique.Count} network(s) heard" + (connection is null ? ", not connected" : $", connected at {connection.SignalPercent}% signal");
    }
}
