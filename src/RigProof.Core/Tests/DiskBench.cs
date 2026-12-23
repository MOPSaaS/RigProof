using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Microsoft.Win32.SafeHandles;

namespace RigProof.Core.Tests;

/// <summary>Outcome of a file-based drive benchmark.</summary>
public sealed class DiskBenchResult
{
    public double SeqWriteBps { get; set; }
    public double SeqReadBps { get; set; }
    public double[] WriteWindowsBps { get; set; } = Array.Empty<double>();
    public double RandomReadIops { get; set; }
    public double RandomReadAvgUs { get; set; }
    public double RandomReadP99Us { get; set; }
    public double RandomWriteIops { get; set; }
    public double RandomWriteAvgUs { get; set; }
    public double MaxIoMs { get; set; }
    public long VerifyErrors { get; set; }
}

/// <summary>
/// Unbuffered file benchmark: writes a random-data file, reads it back verifying every block, then times
/// 4 KB random reads and writes at queue depth 1. Bypasses the Windows cache so the drive itself is measured.
/// </summary>
public sealed unsafe class DiskBench
{
    private const FileOptions NoBuffering = (FileOptions)0x20000000;
    private const int BlockSize = 4 << 20;
    private const int SmallBlock = 4096;
    private const int WindowBlocks = 16;

    public static DiskBenchResult Run(string directory, long fileBytes, int randomSeconds, IProgress<double> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "rigproof.bin");
        var blocks = (int)Math.Max(1, fileBytes / BlockSize);
        var result = new DiskBenchResult();
        var buffer = (byte*)NativeMemory.AlignedAlloc(BlockSize, 4096);
        var hashes = new ulong[blocks];
        var maxTicks = 0L;

        try
        {
            using (var h = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.WriteThrough | NoBuffering))
            {
                // Sequential write.
                var windows = new List<double>();
                var windowBytes = 0L;
                var windowTicks = 0L;
                var total = Stopwatch.StartNew();
                for (var b = 0; b < blocks; b++)
                {
                    ct.ThrowIfCancellationRequested();
                    hashes[b] = Fill(buffer, b);
                    var t0 = Stopwatch.GetTimestamp();
                    RandomAccess.Write(h, new ReadOnlySpan<byte>(buffer, BlockSize), (long)b * BlockSize);
                    var dt = Stopwatch.GetTimestamp() - t0;
                    maxTicks = Math.Max(maxTicks, dt);
                    windowBytes += BlockSize;
                    windowTicks += dt;
                    if ((b + 1) % WindowBlocks == 0 || b == blocks - 1)
                    {
                        windows.Add(windowBytes / (windowTicks / (double)Stopwatch.Frequency));
                        windowBytes = 0;
                        windowTicks = 0;
                    }

                    progress.Report(0.30 * (b + 1) / blocks);
                }

                RandomAccess.FlushToDisk(h);
                result.SeqWriteBps = (double)blocks * BlockSize / total.Elapsed.TotalSeconds;
                result.WriteWindowsBps = windows.ToArray();
            }

            using (var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.None, NoBuffering))
            {
                // Sequential read with verification.
                var total = Stopwatch.StartNew();
                long readTicks = 0;
                for (var b = 0; b < blocks; b++)
                {
                    ct.ThrowIfCancellationRequested();
                    var t0 = Stopwatch.GetTimestamp();
                    var n = RandomAccess.Read(h, new Span<byte>(buffer, BlockSize), (long)b * BlockSize);
                    var dt = Stopwatch.GetTimestamp() - t0;
                    readTicks += dt;
                    maxTicks = Math.Max(maxTicks, dt);
                    if (n != BlockSize || Hash(buffer) != hashes[b])
                    {
                        result.VerifyErrors++;
                    }

                    progress.Report(0.30 + 0.30 * (b + 1) / blocks);
                }

                result.SeqReadBps = (double)blocks * BlockSize / (readTicks / (double)Stopwatch.Frequency);
                total.Stop();

                // Random 4 KB reads, queue depth 1.
                var smallSlots = (long)blocks * BlockSize / SmallBlock;
                var latencies = new List<double>(100_000);
                var rng = (ulong)Stopwatch.GetTimestamp() | 1;
                var phase = Stopwatch.StartNew();
                while (phase.Elapsed.TotalSeconds < randomSeconds)
                {
                    ct.ThrowIfCancellationRequested();
                    rng = Next(rng);
                    var slot = (long)(rng % (ulong)smallSlots);
                    var t0 = Stopwatch.GetTimestamp();
                    RandomAccess.Read(h, new Span<byte>(buffer, SmallBlock), slot * SmallBlock);
                    var dt = Stopwatch.GetTimestamp() - t0;
                    maxTicks = Math.Max(maxTicks, dt);
                    if (latencies.Count < 200_000)
                    {
                        latencies.Add(dt * 1e6 / Stopwatch.Frequency);
                    }

                    progress.Report(0.60 + 0.20 * Math.Min(1, phase.Elapsed.TotalSeconds / randomSeconds));
                }

                if (latencies.Count > 0)
                {
                    latencies.Sort();
                    result.RandomReadAvgUs = latencies.Average();
                    result.RandomReadP99Us = latencies[(int)(latencies.Count * 0.99)];
                    result.RandomReadIops = latencies.Count / phase.Elapsed.TotalSeconds;
                }
            }

            using (var h = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, FileOptions.WriteThrough | NoBuffering))
            {
                // Random 4 KB writes, queue depth 1. Keeps the file valid: each write is fresh random data.
                var smallSlots = (long)blocks * BlockSize / SmallBlock;
                var rng = (ulong)Stopwatch.GetTimestamp() | 3;
                Fill(buffer, 12345);
                var count = 0L;
                double latencySumUs = 0;
                var phase = Stopwatch.StartNew();
                while (phase.Elapsed.TotalSeconds < randomSeconds)
                {
                    ct.ThrowIfCancellationRequested();
                    rng = Next(rng);
                    var slot = (long)(rng % (ulong)smallSlots);
                    var t0 = Stopwatch.GetTimestamp();
                    RandomAccess.Write(h, new ReadOnlySpan<byte>(buffer, SmallBlock), slot * SmallBlock);
                    var dt = Stopwatch.GetTimestamp() - t0;
                    maxTicks = Math.Max(maxTicks, dt);
                    latencySumUs += dt * 1e6 / Stopwatch.Frequency;
                    count++;
                    progress.Report(0.80 + 0.20 * Math.Min(1, phase.Elapsed.TotalSeconds / randomSeconds));
                }

                if (count > 0)
                {
                    result.RandomWriteIops = count / phase.Elapsed.TotalSeconds;
                    result.RandomWriteAvgUs = latencySumUs / count;
                }
            }
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
            TryDelete(path, directory);
        }

        result.MaxIoMs = maxTicks * 1000.0 / Stopwatch.Frequency;
        return result;
    }

    private static void TryDelete(string file, string directory)
    {
        try
        {
            File.Delete(file);
            Directory.Delete(directory, false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leave it. A stale temp file is better than crashing the report.
        }
    }

    private static ulong Next(ulong x)
    {
        x ^= x << 13;
        x ^= x >> 7;
        x ^= x << 17;
        return x;
    }

    private static ulong Fill(byte* buffer, int seed)
    {
        var p = (ulong*)buffer;
        var x = ((ulong)seed + 1) * 0x9E3779B97F4A7C15UL | 1;
        var words = BlockSize / 8;
        for (var i = 0; i < words; i++)
        {
            x = Next(x);
            p[i] = x;
        }

        return Hash(buffer);
    }

    private static ulong Hash(byte* buffer)
    {
        var p = (ulong*)buffer;
        var acc = Vector256<ulong>.Zero;
        var mix = Vector256.Create(0x9E3779B97F4A7C15UL);
        var words = BlockSize / 8;
        for (var i = 0; i < words; i += 4)
        {
            acc = (acc ^ Vector256.Load(p + i)) + mix;
        }

        return Vector256.Sum(acc);
    }

    /// <summary>
    /// Read-only sample scan of the raw disk (needs administrator). Reads 1 MB at evenly spaced offsets
    /// and reports unreadable and slow spots.
    /// </summary>
    public static SurfaceScanResult SurfaceScan(int diskNumber, long diskBytes, int samples, IProgress<double> progress, CancellationToken ct)
    {
        const int chunk = 1 << 20;
        var result = new SurfaceScanResult();
        using var handle = CreateFile($@"\\.\PhysicalDrive{diskNumber}", 0x80000000, 3, IntPtr.Zero, 3, 0x20000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            result.Opened = false;
            return result;
        }

        result.Opened = true;
        var buffer = (byte*)NativeMemory.AlignedAlloc(chunk, 4096);
        try
        {
            var usable = diskBytes / chunk - 1;
            if (usable <= 0)
            {
                return result;
            }

            var step = Math.Max(1, usable / samples);
            for (long pos = 0, n = 0; pos <= usable && n < samples; pos += step, n++)
            {
                ct.ThrowIfCancellationRequested();
                var t0 = Stopwatch.GetTimestamp();
                try
                {
                    RandomAccess.Read(handle, new Span<byte>(buffer, chunk), pos * chunk);
                }
                catch (IOException)
                {
                    result.Unreadable++;
                }

                var ms = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                result.Samples++;
                result.MaxMs = Math.Max(result.MaxMs, ms);
                result.TotalMs += ms;
                if (ms > 500)
                {
                    result.Slow++;
                }

                progress.Report((double)(n + 1) / samples);
            }
        }
        finally
        {
            NativeMemory.AlignedFree(buffer);
        }

        return result;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(
        string fileName, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
}

public sealed class SurfaceScanResult
{
    public bool Opened { get; set; }
    public int Samples { get; set; }
    public int Unreadable { get; set; }
    public int Slow { get; set; }
    public double MaxMs { get; set; }
    public double TotalMs { get; set; }
    public double AverageMs => Samples == 0 ? 0 : TotalMs / Samples;
}
