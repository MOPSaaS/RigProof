using System.Management;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// Every internal drive: identity, health (S.M.A.R.T. and Windows verdict), wear, speed, data integrity,
/// and a read-only surface sample. Handles HDD, SATA SSD and NVMe.
/// </summary>
public sealed class StorageTest : IHealthTest
{
    private enum DriveKind { Hdd, SataSsd, Nvme, Usb, Other }

    private sealed record Drive(
        int Number,
        string Name,
        string Serial,
        string Firmware,
        long Size,
        DriveKind Kind,
        int Health,
        int[] Operational,
        string? PnpId,
        List<Volume> Volumes,
        ManagementObject? Reliability);

    private sealed record Volume(string Letter, long Size, long Free, string FileSystem);

    public string Id => "storage";
    public string Title => "Storage";
    public int Weight => 60;

    public async Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Storage: identifying drives");
        var drives = EnumerateDrives();
        if (drives.Count == 0)
        {
            result.AddFinding(Severity.Critical, "No storage drive detected", "Windows did not report any physical disk.", "Something is badly wrong with storage or its drivers.");
            return;
        }

        var ataSmart = ctx.IsElevated ? Wmi.Query(Wmi.RootWmi, "SELECT * FROM MSStorageDriver_ATAPISmartData") : new List<ManagementObject>();
        var predict = ctx.IsElevated ? Wmi.Query(Wmi.RootWmi, "SELECT * FROM MSStorageDriver_FailurePredictStatus") : new List<ManagementObject>();

        var summaries = new List<string>();
        var done = 0;
        foreach (var drive in drives)
        {
            ct.ThrowIfCancellationRequested();
            var label = $"Disk {drive.Number}: {drive.Name}";
            ctx.Progress.Status($"Storage: checking {drive.Name}");
            result.AddMetric(label, $"{Fmt.DiskSize(drive.Size)} {KindName(drive.Kind)}", string.IsNullOrWhiteSpace(drive.Serial) ? null : $"Serial {drive.Serial}, firmware {drive.Firmware}");

            var isSsd = drive.Kind is DriveKind.SataSsd or DriveKind.Nvme;
            CheckHealth(result, drive);
            var smartOk = CheckSmart(ctx, result, drive, ataSmart, predict, isSsd);
            var share = 1.0 / drives.Count;

            if (drive.Kind == DriveKind.Usb)
            {
                result.AddMetric($"{drive.Name} speed test", "Skipped (USB drive)");
            }
            else
            {
                await Task.Run(() => TestSpeed(ctx, result, drive, ct, f => ctx.Progress.Fraction((done + f * 0.85) * share)), ct).ConfigureAwait(false);
                if (ctx.IsElevated)
                {
                    SurfaceCheck(ctx, result, drive, ct);
                }
                else
                {
                    result.AddMetric($"{drive.Name} surface scan", "Skipped (needs administrator)");
                }
            }

            ctx.Progress.Fraction((++done) * share);
            summaries.Add($"{drive.Name} ({KindName(drive.Kind)}, {Fmt.DiskSize(drive.Size)})" + (smartOk ? string.Empty : ", SMART unavailable"));
        }

        CheckEncryption(ctx, result);
        result.Summary = string.Join("; ", summaries);
    }

    // ---------------------------------------------------------------- inventory

    private static List<Drive> EnumerateDrives()
    {
        var drives = new List<Drive>();
        var win32 = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_DiskDrive");
        foreach (var d in Wmi.Query(Wmi.Storage, "SELECT * FROM MSFT_PhysicalDisk"))
        {
            if (!int.TryParse(d.Str("DeviceId"), out var number))
            {
                continue;
            }

            var bus = (int)d.Long("BusType");
            var media = (int)d.Long("MediaType");
            var spindle = d.Long("SpindleSpeed");
            var kind = bus switch
            {
                17 => DriveKind.Nvme,
                7 => DriveKind.Usb,
                _ when media == 4 => DriveKind.SataSsd,
                _ when media == 3 || spindle > 1 && spindle < uint.MaxValue => DriveKind.Hdd,
                11 or 3 or 8 or 10 => media == 0 && spindle == 0 ? DriveKind.SataSsd : DriveKind.Hdd,
                _ => DriveKind.Other,
            };

            var matching = win32.FirstOrDefault(w => w.Long("Index", -1) == number);
            var volumes = new List<Volume>();
            if (matching is not null)
            {
                try
                {
                    foreach (ManagementObject part in matching.GetRelated("Win32_DiskPartition"))
                    {
                        foreach (ManagementObject disk in part.GetRelated("Win32_LogicalDisk"))
                        {
                            volumes.Add(new Volume(disk.Str("DeviceID"), disk.Long("Size"), disk.Long("FreeSpace"), disk.Str("FileSystem")));
                        }
                    }
                }
                catch (ManagementException)
                {
                    // No volume info: the drive just gets no speed test.
                }
            }

            var ops = d.TryGet("OperationalStatus") is ushort[] arr ? arr.Select(x => (int)x).ToArray() : Array.Empty<int>();
            drives.Add(new Drive(
                number,
                string.IsNullOrWhiteSpace(d.Str("FriendlyName")) ? d.Str("Model") : d.Str("FriendlyName"),
                d.Str("SerialNumber"),
                d.Str("FirmwareVersion"),
                d.Long("Size"),
                kind,
                (int)d.Long("HealthStatus", 5),
                ops,
                matching?.Str("PNPDeviceID"),
                volumes,
                ReliabilityOf(d)));
        }

        return drives.OrderBy(d => d.Number).ToList();
    }

    /// <summary>
    /// The reliability counter (wear, temperature, hours, errors) is only reachable through the disk's association;
    /// enumerating MSFT_StorageReliabilityCounter directly returns nothing. Needs administrator rights.
    /// </summary>
    private static ManagementObject? ReliabilityOf(ManagementObject physicalDisk)
    {
        try
        {
            return physicalDisk.GetRelated("MSFT_StorageReliabilityCounter").Cast<ManagementObject>().FirstOrDefault();
        }
        catch (ManagementException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string KindName(DriveKind k) => k switch
    {
        DriveKind.Hdd => "hard disk (HDD)",
        DriveKind.SataSsd => "SATA SSD",
        DriveKind.Nvme => "NVMe SSD",
        DriveKind.Usb => "USB drive",
        _ => "drive",
    };

    // ---------------------------------------------------------------- health

    private static void CheckHealth(ComponentResult result, Drive d)
    {
        if (d.Health == 2 || d.Operational.Contains(5) || d.Operational.Contains(6))
        {
            result.AddFinding(Severity.Critical, $"Windows reports {d.Name} as unhealthy",
                "The storage subsystem flagged this drive as failing or in error.",
                "Do not buy a machine with a drive Windows already calls unhealthy.");
        }
        else if (d.Health == 1 || d.Operational.Contains(3))
        {
            result.AddFinding(Severity.Warning, $"Windows reports {d.Name} as degraded", "The drive health status is Warning.", "Check the SMART details in this report.");
        }
    }

    /// <summary>Returns true if any SMART-style data could be read.</summary>
    private static bool CheckSmart(
        TestContext ctx,
        ComponentResult result,
        Drive d,
        List<ManagementObject> ataSmart,
        List<ManagementObject> predict,
        bool isSsd)
    {
        var any = false;
        var hoursFlagged = false;
        var counter = d.Reliability;
        var name = d.Name;

        if (counter is not null)
        {
            var wear = counter.Has("Wear") ? counter.Long("Wear", -1) : -1;
            var hours = counter.Has("PowerOnHours") ? counter.Long("PowerOnHours", -1) : -1;
            var temp = counter.Has("Temperature") ? counter.Long("Temperature", -1) : -1;
            var readErr = counter.Has("ReadErrorsUncorrected") ? counter.Long("ReadErrorsUncorrected", -1) : -1;
            var writeErr = counter.Has("WriteErrorsUncorrected") ? counter.Long("WriteErrorsUncorrected", -1) : -1;

            if (hours > 0)
            {
                any = true;
                result.AddMetric($"{name} power-on time", $"{hours:N0} hours ({hours / 8760.0:0.0} years)");
                var limit = isSsd ? 40_000 : 30_000;
                if (hours >= limit)
                {
                    hoursFlagged = true;
                    result.AddFinding(Severity.Warning, $"{name} has run {hours:N0} hours", "That is a lot of use for a storage drive.", "Higher chance of failure from here on.");
                }
            }

            if (wear is >= 0 and <= 100 && isSsd)
            {
                any = true;
                result.AddMetric($"{name} wear", $"{wear}% of rated life used");
                if (wear >= 90)
                {
                    result.AddFinding(Severity.Critical, $"{name} is {wear}% worn out", "It has used nearly all its rated write endurance.", "Expect it to fail or go read-only soon.");
                }
                else if (wear >= 70)
                {
                    result.AddFinding(Severity.Warning, $"{name} is {wear}% worn", "A good part of its rated write endurance is used.");
                }
            }

            if (temp is > 0 and < 150)
            {
                any = true;
                result.AddMetric($"{name} temperature", $"{temp} C");
                if (temp >= 70)
                {
                    result.AddFinding(Severity.Warning, $"{name} is hot ({temp} C)", "Drive temperature is high at idle or light load.", "Check airflow, or whether it was just working hard.");
                }
            }

            if (readErr > 0 || writeErr > 0)
            {
                any = true;
                result.AddFinding(Severity.Warning, $"{name} logged uncorrected errors",
                    $"Read errors: {Math.Max(readErr, 0)}, write errors: {Math.Max(writeErr, 0)}.", "Uncorrected errors mean data was lost or damaged at least once.");
            }
        }

        if (d.PnpId is not null)
        {
            var key = d.PnpId.ToUpperInvariant();
            var smartRow = ataSmart.FirstOrDefault(r => Matches(r.Str("InstanceName"), key));
            if (smartRow?.TryGet("VendorSpecific") is byte[] raw)
            {
                any = true;
                var attributes = SmartAnalyzer.Parse(raw);
                result.AddMetric($"{name} SMART attributes", $"{attributes.Count} read");
                if (counter is null || !counter.Has("PowerOnHours"))
                {
                    if (SmartAnalyzer.PowerOnHours(attributes) is { } h)
                    {
                        result.AddMetric($"{name} power-on time", $"{h:N0} hours ({h / 8760.0:0.0} years)");
                    }
                }

                if (SmartAnalyzer.TemperatureCelsius(attributes) is { } t && (counter is null || !counter.Has("Temperature")))
                {
                    result.AddMetric($"{name} temperature", $"{t} C");
                }

                foreach (var f in SmartAnalyzer.Assess(attributes, isSsd))
                {
                    if (hoursFlagged && f.Title.StartsWith("Very high power-on", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    result.AddFinding(f.Severity, $"{name}: {f.Title}", f.Detail, f.Advice);
                }
            }

            var predictRow = predict.FirstOrDefault(r => Matches(r.Str("InstanceName"), key));
            if (predictRow is not null)
            {
                any = true;
                if (predictRow.Bool("PredictFailure"))
                {
                    result.AddFinding(Severity.Critical, $"{name} predicts its own failure",
                        "The drive's SMART system says failure is imminent.", "Walk away from this drive, or insist it is replaced before you pay.");
                }
            }
        }

        if (!any)
        {
            result.AddFinding(
                Severity.Info,
                $"No SMART health data for {name}",
                ctx.IsElevated
                    ? "The drive or its controller does not expose SMART to Windows (common with USB bridges and some RAID modes)."
                    : "SMART is easier to read when the tester runs as administrator.",
                ctx.IsElevated ? "Check the drive with the maker's own tool if you can." : "Restart RigProof as administrator for the full drive check.");
        }

        return any;
    }

    private static bool Matches(string instanceName, string pnpUpper)
    {
        var inst = instanceName.ToUpperInvariant();
        var trimmed = inst.EndsWith("_0", StringComparison.Ordinal) ? inst[..^2] : inst;
        return trimmed == pnpUpper || inst.StartsWith(pnpUpper, StringComparison.Ordinal);
    }

    // ---------------------------------------------------------------- performance

    private static void TestSpeed(TestContext ctx, ComponentResult result, Drive d, CancellationToken ct, Action<double> progress)
    {
        var volume = d.Volumes
            .Where(v => v.FileSystem is "NTFS" or "ReFS" or "exFAT" or "FAT32")
            .OrderByDescending(v => v.Free)
            .FirstOrDefault();

        if (volume is null)
        {
            result.AddMetric($"{d.Name} speed test", "Skipped (no readable volume)");
            return;
        }

        var wanted = ctx.Settings.StorageFileBytes;
        var usable = volume.Free - (256L << 20);
        var size = Math.Min(wanted, usable / 2);
        if (size < (64L << 20))
        {
            result.AddMetric($"{d.Name} speed test", $"Skipped ({volume.Letter} has too little free space)");
            result.AddFinding(Severity.Info, $"{volume.Letter} is nearly full", $"Only {Fmt.Bytes(volume.Free)} free, which is too little to run a speed test.");
            return;
        }

        var tempRoot = Path.GetPathRoot(Path.GetTempPath()) ?? string.Empty;
        var baseDir = tempRoot.StartsWith(volume.Letter, StringComparison.OrdinalIgnoreCase)
            ? Path.GetTempPath()
            : volume.Letter + @"\";
        var dir = Path.Combine(baseDir, "RigProof_" + Guid.NewGuid().ToString("N")[..8]);

        ctx.Progress.Status($"Storage: speed test on {d.Name} ({volume.Letter})");
        DiskBenchResult bench;
        try
        {
            bench = DiskBench.Run(dir, size, ctx.Settings.StorageRandomSeconds, new Progress<double>(progress), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddMetric($"{d.Name} speed test", $"Could not run: {ex.Message}");
            result.AddFinding(Severity.Warning, $"Speed test failed on {d.Name}", ex.Message,
                "Could be a full or write-protected volume, or a failing drive. If the error says I/O device, treat it as a drive fault.");
            return;
        }

        var n = d.Name;
        result.AddMetric($"{n} sequential read", Fmt.Rate(bench.SeqReadBps), $"{Fmt.Bytes(size)} test file on {volume.Letter}");
        result.AddMetric($"{n} sequential write", Fmt.Rate(bench.SeqWriteBps));
        result.AddMetric($"{n} random 4K read", $"{bench.RandomReadIops:N0} IOPS, {bench.RandomReadAvgUs:N0} us avg, {bench.RandomReadP99Us:N0} us 99th percentile");
        result.AddMetric($"{n} random 4K write", $"{bench.RandomWriteIops:N0} IOPS, {bench.RandomWriteAvgUs:N0} us avg");
        result.AddMetric($"{n} slowest single I/O", Fmt.Ms(bench.MaxIoMs));
        if (bench.WriteWindowsBps.Length > 1)
        {
            result.Series.Add(new DataSeries($"{n} write speed over time", "MB/s", bench.WriteWindowsBps.Select(x => x / 1e6).ToArray(), 0));
        }

        if (bench.VerifyErrors > 0)
        {
            result.AddFinding(Severity.Critical, $"{n} returned wrong data ({bench.VerifyErrors} bad block(s))",
                "Data written to the drive did not read back identically.", "A drive that corrupts data is not safe to use. Do not buy.");
        }

        var (minRead, minWrite) = d.Kind switch
        {
            DriveKind.Hdd => (70e6, 50e6),
            DriveKind.SataSsd => (300e6, 200e6),
            DriveKind.Nvme => (800e6, 400e6),
            _ => (0.0, 0.0),
        };

        if (bench.SeqReadBps < minRead)
        {
            result.AddFinding(Severity.Warning, $"{n} reads slowly ({Fmt.Rate(bench.SeqReadBps)})",
                $"A healthy {KindName(d.Kind)} normally reads faster than {Fmt.Rate(minRead)}.",
                "Possible causes: failing drive, wrong SATA or PCIe link speed, power saving, or a busy background task.");
        }

        if (bench.SeqWriteBps < minWrite)
        {
            result.AddFinding(Severity.Warning, $"{n} writes slowly ({Fmt.Rate(bench.SeqWriteBps)})",
                $"A healthy {KindName(d.Kind)} normally writes faster than {Fmt.Rate(minWrite)}.",
                "Drives that are nearly full, worn or have a dead cache get slow like this.");
        }

        var slowLatencyUs = d.Kind == DriveKind.Hdd ? 30_000 : 1_000;
        if (bench.RandomReadAvgUs > slowLatencyUs)
        {
            result.AddFinding(Severity.Warning, $"{n} has slow random access ({bench.RandomReadAvgUs:N0} us)",
                "Small reads take much longer than they should, which makes Windows feel sluggish.",
                d.Kind == DriveKind.Hdd ? "Normal HDDs take about 8 to 15 ms. Much more means trouble." : "SSDs should answer in well under 1 ms.");
        }

        if (bench.MaxIoMs > 1500)
        {
            result.AddFinding(Severity.Warning, $"{n} froze for {bench.MaxIoMs / 1000:0.0} s during the test",
                "A single read or write took far longer than normal.", "Drives that stall like this are often failing or retrying bad sectors.");
        }

        if (d.Kind is DriveKind.SataSsd or DriveKind.Nvme && bench.WriteWindowsBps.Length >= 4)
        {
            var sorted = bench.WriteWindowsBps.OrderBy(x => x).ToArray();
            var median = sorted[sorted.Length / 2];
            if (sorted[0] < median * 0.25 && sorted[0] < 100e6)
            {
                result.AddFinding(Severity.Info, $"{n} write speed dipped sharply",
                    $"Slowest stretch was {Fmt.Rate(sorted[0])} against a typical {Fmt.Rate(median)}.",
                    "Normal for budget SSDs once their fast cache fills, but check the drive is not nearly full.");
            }
        }
    }

    private static void SurfaceCheck(TestContext ctx, ComponentResult result, Drive d, CancellationToken ct)
    {
        ctx.Progress.Status($"Storage: surface sample on {d.Name}");
        SurfaceScanResult scan;
        try
        {
            scan = DiskBench.SurfaceScan(d.Number, d.Size, ctx.Settings.SurfaceSamples, new Progress<double>(_ => { }), ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            result.AddMetric($"{d.Name} surface scan", $"Could not run: {ex.Message}");
            return;
        }

        if (!scan.Opened || scan.Samples == 0)
        {
            result.AddMetric($"{d.Name} surface scan", "Could not open the raw disk");
            return;
        }

        result.AddMetric($"{d.Name} surface scan", $"{scan.Samples} spots read across the disk, {scan.Unreadable} unreadable, {scan.Slow} slow",
            $"Average {scan.AverageMs:0.0} ms per 1 MB, worst {scan.MaxMs:0} ms. This is a sample, not a full scan.");

        if (scan.Unreadable > 0)
        {
            result.AddFinding(Severity.Critical, $"{d.Name} has {scan.Unreadable} unreadable spot(s)",
                "Parts of the drive could not be read at all.", "Bad areas. Do not trust this drive.");
        }

        if (scan.Slow > 0)
        {
            result.AddFinding(scan.Slow >= 3 ? Severity.Warning : Severity.Info, $"{d.Name} had {scan.Slow} very slow read(s)",
                $"Some areas took over half a second to read (worst {scan.MaxMs:0} ms).", "Weak areas of a drive take long to read as it retries them. Often an early sign of failure.");
        }
    }

    private static void CheckEncryption(TestContext ctx, ComponentResult result)
    {
        if (!ctx.IsElevated)
        {
            return;
        }

        var volumes = Wmi.Query(@"root\cimv2\Security\MicrosoftVolumeEncryption", "SELECT DriveLetter, ProtectionStatus FROM Win32_EncryptableVolume");
        var protectedVolumes = volumes.Where(v => v.Long("ProtectionStatus") == 1).Select(v => v.Str("DriveLetter")).ToList();
        if (protectedVolumes.Count > 0)
        {
            result.AddFinding(Severity.Warning, "BitLocker encryption is on",
                $"Drive(s) {string.Join(", ", protectedVolumes)} are protected by BitLocker.",
                "Make sure the seller gives you the recovery key or wipes the drive before handover, or you may be locked out after a hardware change.");
        }
    }
}
