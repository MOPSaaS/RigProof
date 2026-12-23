using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// Wired network ports (negotiated speed) and, if online, a short internet check on whichever connection
/// Windows is using: packet loss and delay to the router and the internet, plus one download.
/// </summary>
public sealed class NetworkTest : IHealthTest
{
    private static readonly string[] VirtualMarkers =
    {
        "virtual", "vmware", "hyper-v", "vethernet", "vpn", "tap-", "tunnel", "loopback", "bluetooth", "wan miniport", "docker", "wsl", "npcap",
    };

    public string Id => "network";
    public string Title => "Network (Ethernet & Internet)";
    public int Weight => 14;

    public async Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Network: checking Ethernet ports");
        var all = NetworkInterface.GetAllNetworkInterfaces();
        // Win32_NetworkAdapter.PhysicalAdapter drops filter drivers and other pseudo-adapters that also appear as NICs.
        var physical = Wmi.Query(Wmi.Cimv2, "SELECT GUID FROM Win32_NetworkAdapter WHERE PhysicalAdapter = TRUE")
            .Select(a => a.Str("GUID").Trim('{', '}').ToUpperInvariant())
            .ToHashSet();
        var wired = all.Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                                    && (physical.Count == 0 || physical.Contains(n.Id.Trim('{', '}').ToUpperInvariant()))
                                    && !VirtualMarkers.Any(m => n.Description.Contains(m, StringComparison.OrdinalIgnoreCase)
                                                                 || n.Name.Contains(m, StringComparison.OrdinalIgnoreCase))).ToList();

        if (wired.Count == 0)
        {
            result.AddMetric("Ethernet port", "None found");
            if (!ctx.Machine.IsLaptop)
            {
                result.AddFinding(Severity.Warning, "No Ethernet adapter on a desktop", "Desktops almost always have a wired network port.",
                    "The adapter may be disabled, missing its driver, or damaged.");
            }
        }

        foreach (var nic in wired)
        {
            var up = nic.OperationalStatus == OperationalStatus.Up;
            var mbps = nic.Speed / 1_000_000;
            result.AddMetric($"Ethernet: {nic.Description}", up ? $"Connected at {mbps} Mbps" : "No cable connected");
            if (up && mbps is > 0 and < 1000 && IsGigabitAdapter(nic.Description))
            {
                result.AddFinding(Severity.Warning, $"Ethernet only linked at {mbps} Mbps",
                    "This is a gigabit-class adapter but it negotiated a slower link.",
                    "Usually a worn cable, a damaged port, or a slow switch. Try another cable and port.");
            }
        }

        if (!ctx.AllowInternet)
        {
            result.AddMetric("Internet check", "Switched off in options");
            result.Summary = "Wired ports checked, internet check off.";
            return;
        }

        ct.ThrowIfCancellationRequested();
        var route = FindDefaultRoute(all);
        if (route is null)
        {
            result.AddMetric("Internet check", "Skipped (not connected to a network)");
            result.Summary = "Not connected to a network.";
            return;
        }

        result.AddMetric("Using connection", $"{route.Name} ({route.Description})");
        var gateway = route.GetIPProperties().GatewayAddresses.Select(g => g.Address).FirstOrDefault(a => a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork);

        if (gateway is not null)
        {
            ctx.Progress.Status("Network: pinging the router");
            var g = await PingBurst(gateway, ctx.Settings.NetworkPings, ct).ConfigureAwait(false);
            result.AddMetric("Router", $"{g.LossPercent:0}% loss, {g.AverageMs:0.#} ms average, {g.JitterMs:0.#} ms jitter");
            if (g.LossPercent >= 5)
            {
                result.AddFinding(g.LossPercent >= 20 ? Severity.Critical : Severity.Warning, $"{g.LossPercent:0}% packets lost to the router",
                    "A healthy link to your own router loses nothing.",
                    route.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
                        ? "On Wi-Fi this means a weak signal, interference, or a poor antenna or card. Move closer and re-test."
                        : "On a cable this means a bad cable, port or adapter.");
            }
        }

        ctx.Progress.Status("Network: pinging the internet");
        var net = await PingBurst(IPAddress.Parse("1.1.1.1"), ctx.Settings.NetworkPings, ct).ConfigureAwait(false);
        result.AddMetric("Internet (1.1.1.1)", net.Received == 0 ? "No reply" : $"{net.LossPercent:0}% loss, {net.AverageMs:0.#} ms average");
        if (net.Received == 0)
        {
            result.Summary = "Connected to a network but no internet.";
            result.AddFinding(Severity.Info, "No internet reply", "The network has no internet or blocks ping.", "Try a phone hotspot to run the speed check.");
            return;
        }

        ctx.Progress.Status("Network: download speed check");
        var mbit = await Download(ctx.Settings.DownloadBytes, ct).ConfigureAwait(false);
        if (mbit is { } speed)
        {
            result.AddMetric("Download speed", $"{speed:0} Mbps", "Limited by this network and its internet plan as much as by the PC.");
        }
        else
        {
            result.AddMetric("Download speed", "Could not measure");
        }

        result.Summary = $"{route.NetworkInterfaceType.ToString().Replace("Wireless80211", "Wi-Fi")}, {net.AverageMs:0} ms to internet" + (mbit is null ? string.Empty : $", {mbit:0} Mbps down");
    }

    private static bool IsGigabitAdapter(string description)
        => new[] { "gigabit", "gbe", "2.5g", "i219", "i210", "i211", "i225", "i226", "rtl8111", "rtl8168", "rtl8125", "killer", "gaming" }
            .Any(m => description.Contains(m, StringComparison.OrdinalIgnoreCase));

    private static NetworkInterface? FindDefaultRoute(NetworkInterface[] all)
    {
        if (GetBestInterface(BitConverter.ToUInt32(IPAddress.Parse("1.1.1.1").GetAddressBytes(), 0), out var index) != 0)
        {
            return null;
        }

        return all.FirstOrDefault(n =>
        {
            try
            {
                return n.Supports(NetworkInterfaceComponent.IPv4) && n.GetIPProperties().GetIPv4Properties().Index == (int)index;
            }
            catch (NetworkInformationException)
            {
                return false;
            }
        });
    }

    private readonly record struct PingStats(int Sent, int Received, double AverageMs, double JitterMs)
    {
        public double LossPercent => Sent == 0 ? 0 : 100.0 * (Sent - Received) / Sent;
    }

    private static async Task<PingStats> PingBurst(IPAddress target, int count, CancellationToken ct)
    {
        using var ping = new Ping();
        var times = new List<double>();
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var reply = await ping.SendPingAsync(target, 1500).ConfigureAwait(false);
                if (reply.Status == IPStatus.Success)
                {
                    times.Add(reply.RoundtripTime);
                }
            }
            catch (PingException)
            {
                // Counts as a lost packet.
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        if (times.Count == 0)
        {
            return new PingStats(count, 0, 0, 0);
        }

        var avg = times.Average();
        var jitter = times.Count > 1 ? times.Zip(times.Skip(1), (a, b) => Math.Abs(b - a)).Average() : 0;
        return new PingStats(count, times.Count, avg, jitter);
    }

    private static async Task<double?> Download(long bytes, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(25) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RigProof");
            var sw = Stopwatch.StartNew();
            using var response = await http.GetAsync($"https://speed.cloudflare.com/__down?bytes={bytes}", HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[256 * 1024];
            long total = 0;
            int n;
            while ((n = await stream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                total += n;
            }

            return total * 8.0 / 1e6 / Math.Max(0.05, sw.Elapsed.TotalSeconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            ct.ThrowIfCancellationRequested();
            return null;
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetBestInterface(uint destAddr, out uint bestIfIndex);
}
