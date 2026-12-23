using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// Mines the Windows System event log for the machine's medical history: blue screens, hardware errors,
/// disk errors, unexpected power loss and signs that the log was wiped.
/// </summary>
public sealed class EventLogTest : IHealthTest
{
    private const int LookbackDays = 90;
    private const long LookbackMs = LookbackDays * 86_400_000L;

    public string Id => "history";
    public string Title => "Crash & Error History";
    public int Weight => 5;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Reading Windows event log");

        var oldest = FindOldestEvent();
        if (oldest is null)
        {
            result.Status = ComponentStatus.Skipped;
            result.Summary = "The Windows event log could not be read.";
            return Task.CompletedTask;
        }

        var coverageDays = (DateTime.Now - oldest.Value).TotalDays;
        result.AddMetric("Log history available", $"{(int)coverageDays} days (since {oldest.Value:yyyy-MM-dd})");

        var bugchecks = Read("Microsoft-Windows-WER-SystemErrorReporting", new[] { 1001 }, LookbackMs, withMessage: true);
        var whea = Read("Microsoft-Windows-WHEA-Logger", null, LookbackMs, levelMax: 3);
        var diskErrors = Read("disk", new[] { 7, 11, 51, 153 }, LookbackMs);
        var ntfs = Read("Ntfs", new[] { 55 }, LookbackMs);
        var power = Read("Microsoft-Windows-Kernel-Power", new[] { 41 }, LookbackMs);
        var tdr = Read("Display", new[] { 4101 }, LookbackMs);
        var cleared = Read("Microsoft-Windows-Eventlog", new[] { 104 }, 365 * 86_400_000L);
        ct.ThrowIfCancellationRequested();

        result.AddMetric($"Blue screens ({LookbackDays} d)", bugchecks.Count.ToString());
        result.AddMetric($"Hardware errors, WHEA ({LookbackDays} d)", whea.Count.ToString());
        result.AddMetric($"Disk errors ({LookbackDays} d)", diskErrors.Count.ToString());
        result.AddMetric($"Unexpected shutdowns ({LookbackDays} d)", power.Count.ToString());
        result.AddMetric($"Graphics driver resets ({LookbackDays} d)", tdr.Count.ToString());

        if (bugchecks.Count > 0)
        {
            var codes = bugchecks
                .Select(e => Regex.Match(e.Message ?? string.Empty, "0x[0-9a-fA-F]+").Value)
                .Where(c => c.Length > 0)
                .GroupBy(c => c.ToLowerInvariant())
                .OrderByDescending(g => g.Count())
                .Take(3)
                .Select(g => $"{g.Key} x{g.Count()}");
            result.AddFinding(
                bugchecks.Count >= 3 ? Severity.Critical : Severity.Warning,
                $"{bugchecks.Count} blue screen crash(es) in {LookbackDays} days",
                $"Windows crashed with a stop error. Latest: {bugchecks.Max(e => e.Time):yyyy-MM-dd}. Codes: {string.Join(", ", codes)}.",
                "Repeated crashes point to failing RAM, storage, overheating or bad drivers. Ask the seller what they did about it.");
        }

        if (whea.Count > 0)
        {
            result.AddFinding(
                whea.Count >= 10 ? Severity.Critical : Severity.Warning,
                $"{whea.Count} hardware error report(s) (WHEA)",
                $"The CPU, memory or PCIe bus reported errors to Windows. Latest: {whea.Max(e => e.Time):yyyy-MM-dd}.",
                "WHEA events are the hardware itself complaining. Many of them is a strong reason to walk away or demand a discount.");
        }

        if (diskErrors.Count > 0)
        {
            var ids = string.Join(", ", diskErrors.GroupBy(e => e.Id).OrderBy(g => g.Key).Select(g => $"ID {g.Key} x{g.Count()}"));
            result.AddFinding(
                diskErrors.Count >= 20 ? Severity.Critical : Severity.Warning,
                $"{diskErrors.Count} disk error event(s)",
                $"Windows logged storage errors ({ids}). Latest: {diskErrors.Max(e => e.Time):yyyy-MM-dd}.",
                "Bad blocks, controller errors and retries are early signs of a dying drive or a bad cable.");
        }

        if (ntfs.Count > 0)
        {
            result.AddFinding(
                Severity.Warning,
                $"{ntfs.Count} file system corruption event(s)",
                "NTFS reported corruption of its structures.",
                "Often follows power loss or a failing drive. Check the drive SMART results in this report.");
        }

        if (power.Count >= 3)
        {
            result.AddFinding(
                power.Count >= 25 ? Severity.Critical : Severity.Warning,
                $"{power.Count} unexpected shutdown(s) in {LookbackDays} days",
                "The PC lost power or restarted without a clean shutdown (Kernel-Power event 41).",
                "Can mean a failing power supply, overheating protection, a dying battery or a hard crash.");
        }

        if (tdr.Count >= 3)
        {
            result.AddFinding(
                tdr.Count >= 10 ? Severity.Critical : Severity.Warning,
                $"Graphics driver stopped responding {tdr.Count} times",
                "Windows had to reset the display driver, which usually means an unstable or overheating GPU.",
                "Run the GPU stress test again and watch for screen flicker or artifacts.");
        }

        if (cleared.Count > 0)
        {
            result.AddFinding(
                Severity.Warning,
                "The event log was cleared",
                $"The System log was wiped on {cleared.Max(e => e.Time):yyyy-MM-dd}. The history above may be incomplete.",
                "Clearing logs is sometimes routine cleanup and sometimes hides crashes. A clean history here proves less than it normally would.");
        }

        if (coverageDays < 14 && bugchecks.Count + whea.Count + diskErrors.Count + power.Count == 0)
        {
            result.AddFinding(
                Severity.Info,
                "Very little history to judge from",
                $"The event log only goes back {(int)coverageDays} days, so a clean result means less.",
                "Common after a Windows reset. Rely more on the live tests.");
        }

        var issues = bugchecks.Count + whea.Count + diskErrors.Count + ntfs.Count + (power.Count >= 3 ? power.Count : 0);
        result.Summary = issues == 0 ? $"No crash or hardware errors in the last {LookbackDays} days." : $"{issues} error event(s) in the last {LookbackDays} days.";
        return Task.CompletedTask;
    }

    private sealed record LogEvent(int Id, DateTime Time, string? Message);

    private static List<LogEvent> Read(string provider, int[]? ids, long lookbackMs, int levelMax = 5, bool withMessage = false)
    {
        var filter = $"Provider[@Name='{provider}']";
        if (ids is { Length: > 0 })
        {
            filter += " and (" + string.Join(" or ", ids.Select(i => $"EventID={i}")) + ")";
        }

        if (levelMax < 5)
        {
            filter += $" and (Level >= 1 and Level <= {levelMax})";
        }

        var xpath = $"*[System[{filter} and TimeCreated[timediff(@SystemTime) <= {lookbackMs}]]]";
        var events = new List<LogEvent>();
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath));
            EventRecord? record;
            while ((record = reader.ReadEvent()) is not null)
            {
                using (record)
                {
                    string? message = null;
                    if (withMessage)
                    {
                        try { message = record.FormatDescription(); } catch (EventLogException) { }
                    }

                    events.Add(new LogEvent(record.Id, record.TimeCreated ?? DateTime.MinValue, message));
                }
            }
        }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
        {
            // Treat an unreadable log as "no events". The oldest-event probe already reported whether the log is usable.
        }

        return events;
    }

    private static DateTime? FindOldestEvent()
    {
        DateTime? best = null;
        foreach (var reverse in new[] { false, true })
        {
            try
            {
                var query = new EventLogQuery("System", PathType.LogName, "*") { ReverseDirection = reverse };
                using var reader = new EventLogReader(query);
                using var record = reader.ReadEvent();
                if (record?.TimeCreated is { } t && (best is null || t < best))
                {
                    best = t;
                }
            }
            catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException)
            {
                return best;
            }
        }

        return best;
    }
}
