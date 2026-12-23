using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// RAM inventory (slots, channels, speed), bandwidth, and a pattern-based integrity test over as much
/// free memory as Windows will safely hand out.
/// </summary>
public sealed unsafe class MemoryTest : IHealthTest
{
    private const long MinTestBytes = 128L << 20;
    private const long BlockBytes = 4L << 20;

    private enum Pattern { Aaaa, Fives, Address, Random, Walking, Ones, Zeros, InvertedRandom }

    private static readonly Pattern[] PatternOrder =
    {
        Pattern.Aaaa, Pattern.Fives, Pattern.Address, Pattern.Random,
        Pattern.Walking, Pattern.Ones, Pattern.Zeros, Pattern.InvertedRandom,
    };

    public string Id => "memory";
    public string Title => "Memory (RAM)";
    public int Weight => 30;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("RAM: reading module details");
        var inventory = ReadInventory(result);
        ctx.Progress.Fraction(0.05);

        var status = new MemoryStatus { Length = (uint)sizeof(MemoryStatus) };
        if (!GlobalMemoryStatusEx(ref status))
        {
            result.AddFinding(Severity.Info, "Could not read free memory", "Windows did not report free RAM, so the integrity test was skipped.");
            return Task.CompletedTask;
        }

        var testBytes = Math.Min(ctx.Settings.MemoryMaxTestBytes, (long)(status.AvailPhys / 2));
        testBytes &= ~(BlockBytes - 1);
        if (testBytes < MinTestBytes)
        {
            result.AddFinding(Severity.Warning, "Very little free RAM to test",
                $"Only {Fmt.Bytes(status.AvailPhys)} is free, so a meaningful test could not run.",
                "Close other programs and run the test again.");
            return Task.CompletedTask;
        }

        void* region;
        try
        {
            region = NativeMemory.AlignedAlloc((nuint)testBytes, 4096);
        }
        catch (OutOfMemoryException)
        {
            result.AddFinding(Severity.Warning, "Could not allocate test memory", "Windows refused to hand out the test region.", "Close other programs and retry.");
            return Task.CompletedTask;
        }

        try
        {
            var threads = Math.Clamp(Environment.ProcessorCount, 1, 16);
            ctx.Progress.Status("RAM: measuring bandwidth");
            var bandwidth = MeasureBandwidth((ulong*)region, testBytes, threads, ct);
            ctx.Progress.Fraction(0.25);
            ReportBandwidth(result, bandwidth, inventory);

            var passes = Math.Clamp(ctx.Settings.MemoryPasses, 1, PatternOrder.Length);
            var errors = RunPatternTests(ctx, (ulong*)region, testBytes, threads, passes, ct, out var firstBad);
            var visibleGb = status.TotalPhys / (double)(1L << 30);
            result.AddMetric("Memory tested", $"{Fmt.Bytes(testBytes)} of {Fmt.Bytes(status.TotalPhys)}, {passes} pattern(s)",
                "Windows keeps the rest for itself. Use MemTest86 from a USB stick for full-coverage testing.");
            result.AddMetric("Errors found", errors.ToString());

            if (errors > 0)
            {
                var where = string.Join(", ", firstBad.Take(5).Select(o => $"+0x{o:X}"));
                result.AddFinding(
                    Severity.Critical,
                    $"RAM returned {errors} wrong value(s)",
                    $"Data written to memory did not read back the same. First bad offsets in the test region: {where}.",
                    "Faulty RAM or an unstable memory overclock (XMP/EXPO). Retest with one stick at a time. Do not buy with failing RAM.");
            }

            result.Summary = errors > 0
                ? $"{errors} memory error(s)!"
                : $"{visibleGb:0.#} GB, no errors in {Fmt.Bytes(testBytes)} tested";
        }
        finally
        {
            NativeMemory.AlignedFree(region);
        }

        return Task.CompletedTask;
    }

    // ---------------------------------------------------------------- inventory

    private sealed record Inventory(int Modules, int Slots, bool IsLpddr, double? RatedMts, double? ConfiguredMts, ulong InstalledBytes);

    private static Inventory ReadInventory(ComponentResult result)
    {
        var modules = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_PhysicalMemory");
        var slots = (int)Wmi.Query(Wmi.Cimv2, "SELECT MemoryDevices FROM Win32_PhysicalMemoryArray").Sum(a => a.Long("MemoryDevices"));
        var cs = Wmi.Query(Wmi.Cimv2, "SELECT TotalPhysicalMemory FROM Win32_ComputerSystem").FirstOrDefault();
        var visible = (ulong)(cs?.Long("TotalPhysicalMemory") ?? 0);

        if (modules.Count == 0)
        {
            result.AddMetric("Installed", visible > 0 ? Fmt.Bytes(visible) : "Unknown", "Module details were not exposed by the firmware.");
            return new Inventory(0, slots, false, null, null, visible);
        }

        ulong installed = 0;
        var sizes = new HashSet<long>();
        var speeds = new HashSet<long>();
        var makers = new HashSet<string>();
        var lpddr = false;
        long rated = 0, configured = 0;
        var index = 1;

        foreach (var m in modules)
        {
            var cap = m.Long("Capacity");
            installed += (ulong)cap;
            sizes.Add(cap);
            var speed = m.Long("Speed");
            var conf = m.Long("ConfiguredClockSpeed");
            speeds.Add(conf > 0 ? conf : speed);
            rated = Math.Max(rated, speed);
            configured = conf > 0 ? (configured == 0 ? conf : Math.Min(configured, conf)) : configured;
            var type = MemoryType((int)m.Long("SMBIOSMemoryType"), (int)m.Long("MemoryType"));
            lpddr |= type.StartsWith("LPDDR", StringComparison.Ordinal);
            makers.Add(m.Str("Manufacturer"));
            var running = conf > 0 && conf != speed ? $", running at {conf}" : string.Empty;
            result.AddMetric(
                $"Module {index++}: {m.Str("DeviceLocator")}",
                $"{Fmt.Bytes(cap)} {type} {speed} MT/s{running}",
                $"{m.Str("Manufacturer")} {m.Str("PartNumber")}".Trim());
        }

        result.AddMetric("Installed", $"{Fmt.Bytes(installed)} in {modules.Count} module(s)" + (slots > 0 ? $", {slots} slot(s) on board" : string.Empty));

        if (modules.Count == 1 && slots >= 2 && !lpddr)
        {
            result.AddFinding(Severity.Warning, "Single memory module (single channel)",
                $"Only 1 of {slots} slots is used, so memory runs in single-channel mode at about half the bandwidth.",
                "It hurts integrated graphics and heavy multitasking most. A matching second stick is a cheap upgrade.");
        }

        if (sizes.Count > 1)
        {
            result.AddFinding(Severity.Info, "Mixed module sizes", "The memory sticks are not the same size, so part of memory may run in a slower mode.");
        }

        if (speeds.Count > 1)
        {
            result.AddFinding(Severity.Info, "Mixed module speeds", "The sticks are rated differently. They all run at the speed of the slowest.");
        }

        if (configured > 0 && rated > 0 && configured < rated * 0.9 && !lpddr)
        {
            result.AddFinding(Severity.Info, "RAM runs below its rated speed",
                $"The sticks are rated {rated} MT/s but run at {configured} MT/s.",
                "XMP or EXPO may be switched off in BIOS. A free speed-up on desktops, or the CPU or board may not support the rating.");
        }

        if (visible > 0 && installed > 0 && visible < installed * 0.85)
        {
            result.AddFinding(Severity.Warning, "Windows sees much less RAM than is installed",
                $"{Fmt.Bytes(installed)} installed but only {Fmt.Bytes(visible)} is usable.",
                "Integrated graphics can reserve some. A big gap can mean a faulty or badly seated stick, a 32-bit Windows, or a BIOS limit.");
        }

        if (installed < 7UL << 30)
        {
            result.AddFinding(Severity.Info, "Low memory for modern Windows", $"{Fmt.Bytes(installed)} is tight for Windows 11 and today's browsers.", "Check whether it can be upgraded.");
        }

        return new Inventory(modules.Count, slots, lpddr, rated > 0 ? rated : null, configured > 0 ? configured : null, installed);
    }

    private static string MemoryType(int smbios, int legacy) => smbios switch
    {
        20 => "DDR",
        21 => "DDR2",
        24 => "DDR3",
        26 => "DDR4",
        27 => "LPDDR",
        28 => "LPDDR2",
        29 => "LPDDR3",
        30 => "LPDDR4",
        34 => "DDR5",
        35 => "LPDDR5",
        _ => legacy switch { 20 => "DDR", 21 => "DDR2", 24 => "DDR3", _ => "RAM" },
    };

    // ---------------------------------------------------------------- bandwidth

    private readonly record struct Bandwidth(double ReadBps, double WriteBps, double CopyBps);

    private static Bandwidth MeasureBandwidth(ulong* region, long bytes, int threads, CancellationToken ct)
    {
        var words = bytes / 8;
        var slice = words / threads / 4 * 4;
        double bestRead = 0, bestWrite = 0, bestCopy = 0;

        // Touch everything once so page faults are not measured.
        Parallel.For(0, threads, i => new Span<ulong>(region + i * slice, (int)Math.Min(slice, int.MaxValue)).Clear());

        for (var rep = 0; rep < 3; rep++)
        {
            ct.ThrowIfCancellationRequested();
            var sw = Stopwatch.StartNew();
            var sums = new ulong[threads];
            Parallel.For(0, threads, i => sums[i] = ReadSlice(region + i * slice, slice));
            bestRead = Math.Max(bestRead, threads * slice * 8 / sw.Elapsed.TotalSeconds);
            GC.KeepAlive(sums);

            sw.Restart();
            Parallel.For(0, threads, i => WriteSlice(region + i * slice, slice));
            bestWrite = Math.Max(bestWrite, threads * slice * 8 / sw.Elapsed.TotalSeconds);

            var half = slice / 2 * 8;
            sw.Restart();
            Parallel.For(0, threads, i =>
            {
                var s = region + i * slice;
                Buffer.MemoryCopy(s, s + slice / 2, half, half);
            });
            bestCopy = Math.Max(bestCopy, threads * half * 2 / sw.Elapsed.TotalSeconds);
        }

        return new Bandwidth(bestRead, bestWrite, bestCopy);
    }

    private static ulong ReadSlice(ulong* p, long words)
    {
        // Four independent accumulators keep enough loads in flight to saturate the memory controller.
        var a0 = Vector256<ulong>.Zero;
        var a1 = a0;
        var a2 = a0;
        var a3 = a0;
        long i = 0;
        for (; i + 16 <= words; i += 16)
        {
            a0 += Vector256.Load(p + i);
            a1 += Vector256.Load(p + i + 4);
            a2 += Vector256.Load(p + i + 8);
            a3 += Vector256.Load(p + i + 12);
        }

        for (; i + 4 <= words; i += 4)
        {
            a0 += Vector256.Load(p + i);
        }

        return Vector256.Sum(a0 + a1 + a2 + a3);
    }

    private static void WriteSlice(ulong* p, long words)
    {
        var v = Vector256.Create(0xA5A5A5A5A5A5A5A5UL);
        for (long i = 0; i + 4 <= words; i += 4)
        {
            Vector256.Store(v, p + i);
        }
    }

    private static void ReportBandwidth(ComponentResult result, Bandwidth bw, Inventory inv)
    {
        result.AddMetric("Read bandwidth", $"{bw.ReadBps / 1e9:0.0} GB/s");
        result.AddMetric("Write bandwidth", $"{bw.WriteBps / 1e9:0.0} GB/s");
        result.AddMetric("Copy bandwidth", $"{bw.CopyBps / 1e9:0.0} GB/s");

        var mts = inv.ConfiguredMts ?? inv.RatedMts;
        if (mts is null || inv.IsLpddr || inv.Modules == 0)
        {
            return;
        }

        var channels = Math.Min(inv.Modules, 2);
        var theoretical = mts.Value * 1e6 * 8 * channels;
        var efficiency = bw.ReadBps / theoretical;
        result.AddMetric("Read vs theoretical peak", $"{efficiency * 100:0}% of {theoretical / 1e9:0} GB/s", $"{mts:0} MT/s x {channels} channel(s)");

        if (efficiency < 0.20)
        {
            result.AddFinding(Severity.Warning, "Memory bandwidth is far below its rating",
                $"Measured {bw.ReadBps / 1e9:0.0} GB/s against about {theoretical / 1e9:0} GB/s possible.",
                "Often a sign of single-channel operation, a slow fallback speed, or heavy background load. Re-run with other apps closed.");
        }
    }

    // ---------------------------------------------------------------- integrity

    private static long RunPatternTests(
        TestContext ctx,
        ulong* region,
        long bytes,
        int threads,
        int passes,
        CancellationToken ct,
        out List<long> firstBad)
    {
        var words = bytes / 8;
        var slice = words / threads / 512 * 512;
        long errors = 0;
        var bad = new List<long>();
        var badLock = new object();
        var totalSteps = passes * 2;
        var done = 0;

        for (var p = 0; p < passes; p++)
        {
            var pattern = PatternOrder[p];
            ctx.Progress.Status($"RAM: pattern {p + 1} of {passes} ({pattern}) write");
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, t =>
                WriteSlicePattern(region + t * slice, slice, pattern, (ulong)(t + 1) * 0x9E3779B97F4A7C15UL, ct));
            ctx.Progress.Fraction(0.25 + 0.75 * ++done / totalSteps);

            ctx.Progress.Status($"RAM: pattern {p + 1} of {passes} ({pattern}) verify");
            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct }, t =>
            {
                var local = VerifySlicePattern(region + t * slice, slice, pattern, (ulong)(t + 1) * 0x9E3779B97F4A7C15UL, ct, out var offsets);
                if (local > 0)
                {
                    Interlocked.Add(ref errors, local);
                    lock (badLock)
                    {
                        bad.AddRange(offsets.Take(8).Select(o => t * slice * 8 + o));
                    }
                }
            });
            ctx.Progress.Fraction(0.25 + 0.75 * ++done / totalSteps);
        }

        firstBad = bad.OrderBy(o => o).ToList();
        return Interlocked.Read(ref errors);
    }

    private static ulong Expected(Pattern pattern, ulong* address, long index, ref ulong rng)
    {
        switch (pattern)
        {
            case Pattern.Aaaa: return 0xAAAAAAAAAAAAAAAAUL;
            case Pattern.Fives: return 0x5555555555555555UL;
            case Pattern.Ones: return ulong.MaxValue;
            case Pattern.Zeros: return 0UL;
            case Pattern.Walking: return 1UL << (int)(index & 63);
            case Pattern.Address: return (ulong)address ^ 0xC3A5C3A5C3A5C3A5UL;
            default:
                rng ^= rng << 13;
                rng ^= rng >> 7;
                rng ^= rng << 17;
                return pattern == Pattern.InvertedRandom ? ~rng : rng;
        }
    }

    private static void WriteSlicePattern(ulong* start, long words, Pattern pattern, ulong seed, CancellationToken ct)
    {
        var rng = seed | 1;
        var blockWords = BlockBytes / 8;
        for (long b = 0; b < words; b += blockWords)
        {
            ct.ThrowIfCancellationRequested();
            var end = Math.Min(words, b + blockWords);
            for (var i = b; i < end; i++)
            {
                start[i] = Expected(pattern, start + i, i, ref rng);
            }
        }
    }

    private static long VerifySlicePattern(ulong* start, long words, Pattern pattern, ulong seed, CancellationToken ct, out List<long> offsets)
    {
        offsets = new List<long>();
        long errors = 0;
        var rng = seed | 1;
        var blockWords = BlockBytes / 8;
        for (long b = 0; b < words; b += blockWords)
        {
            ct.ThrowIfCancellationRequested();
            var end = Math.Min(words, b + blockWords);
            for (var i = b; i < end; i++)
            {
                var expected = Expected(pattern, start + i, i, ref rng);
                if (start[i] != expected)
                {
                    errors++;
                    if (offsets.Count < 16)
                    {
                        offsets.Add(i * 8);
                    }
                }
            }
        }

        return errors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);
}
