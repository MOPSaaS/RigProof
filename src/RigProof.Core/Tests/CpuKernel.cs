using System.Numerics;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace RigProof.Core.Tests;

/// <summary>
/// A deterministic, cache-resident workload mixing integer, scalar floating point and wide-vector math.
/// The same seed must always produce the same result on a healthy CPU, so a mismatch is a computation
/// error. Each call is meant to take about a millisecond.
/// </summary>
internal static class CpuKernel
{
    private const int IntegerRounds = 40_000;
    private const int ScalarRounds = 30_000;
    private const int VectorRounds = 12_000;

    public static ulong Run(ulong seed)
    {
        var acc = IntegerPart(seed);
        acc ^= BitConverter.DoubleToUInt64Bits(ScalarPart(seed));
        acc ^= VectorPart(seed);
        return acc;
    }

    private static ulong IntegerPart(ulong seed)
    {
        var x = seed | 1UL;
        ulong acc = 0;
        for (var i = 0; i < IntegerRounds; i++)
        {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            acc += x * 0x9E3779B97F4A7C15UL;
            acc = BitOperations.RotateLeft(acc, 5) ^ x;
        }

        return acc;
    }

    private static double ScalarPart(ulong seed)
    {
        var a = 1.0 + (seed & 0xFFFF) * 1e-6;
        var b = 0.5;
        var c = 0.25;
        for (var i = 0; i < ScalarRounds; i++)
        {
            a = a * 1.0000001 + 1e-9;
            b = b * 0.9999999 + a * 1e-7;
            c = Math.Sqrt(c + b * 1e-3);
        }

        return a + b + c;
    }

    private static ulong VectorPart(ulong seed)
    {
        // 256-bit lanes when the CPU has them (the hottest path), otherwise 128-bit.
        if (Vector256.IsHardwareAccelerated)
        {
            return Vector256Part(seed);
        }

        return Vector128Part(seed);
    }

    private static ulong Vector256Part(ulong seed)
    {
        var s = 1.0 + (seed & 0xFFF) * 1e-6;
        var m = Vector256.Create(1.0000001);
        var k = Vector256.Create(1e-9);
        var v0 = Vector256.Create(s, s + 1, s + 2, s + 3);
        var v1 = Vector256.Create(s + 4, s + 5, s + 6, s + 7);
        var v2 = Vector256.Create(s + 8, s + 9, s + 10, s + 11);
        var v3 = Vector256.Create(s + 12, s + 13, s + 14, s + 15);
        var useFma = Fma.IsSupported;

        for (var i = 0; i < VectorRounds; i++)
        {
            if (useFma)
            {
                v0 = Fma.MultiplyAdd(v0, m, k);
                v1 = Fma.MultiplyAdd(v1, m, k);
                v2 = Fma.MultiplyAdd(v2, m, k);
                v3 = Fma.MultiplyAdd(v3, m, k);
            }
            else
            {
                v0 = v0 * m + k;
                v1 = v1 * m + k;
                v2 = v2 * m + k;
                v3 = v3 * m + k;
            }
        }

        var sum = v0 + v1 + v2 + v3;
        return BitConverter.DoubleToUInt64Bits(Vector256.Sum(sum));
    }

    private static ulong Vector128Part(ulong seed)
    {
        var s = 1.0 + (seed & 0xFFF) * 1e-6;
        var m = Vector128.Create(1.0000001);
        var k = Vector128.Create(1e-9);
        var v0 = Vector128.Create(s, s + 1);
        var v1 = Vector128.Create(s + 2, s + 3);
        var v2 = Vector128.Create(s + 4, s + 5);
        var v3 = Vector128.Create(s + 6, s + 7);

        for (var i = 0; i < VectorRounds * 2; i++)
        {
            v0 = v0 * m + k;
            v1 = v1 * m + k;
            v2 = v2 * m + k;
            v3 = v3 * m + k;
        }

        var sum = v0 + v1 + v2 + v3;
        return BitConverter.DoubleToUInt64Bits(Vector128.Sum(sum));
    }
}
