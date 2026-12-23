using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Vortice.D3DCompiler;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace RigProof.Core.Tests;

/// <summary>Result of the GPU compute stress and VRAM checks on one adapter.</summary>
public sealed class GpuComputeResult
{
    public bool DeviceCreated { get; set; }
    public string? Failure { get; set; }
    public bool DeviceRemoved { get; set; }
    public double IntGops { get; set; }
    public double FloatGflops { get; set; }
    public long Dispatches { get; set; }
    public long ComputeErrors { get; set; }
    public long CpuMismatches { get; set; }
    public long VramTestedBytes { get; set; }
    public long VramErrors { get; set; }
    public double[] Throughput { get; set; } = Array.Empty<double>();
}

/// <summary>
/// Direct3D 11 compute workloads that run on any DirectX 11 GPU (NVIDIA, AMD, Intel) without drivers or SDKs.
/// Integer results are verified against the CPU, the whole output is compared run to run, and VRAM is
/// filled and read back on the GPU itself.
/// </summary>
public sealed class GpuCompute
{
    private const int GroupSize = 256;
    private const int Groups = 1024;
    private const int Threads = GroupSize * Groups;
    private const int CpuVerifyThreads = 32;
    private const int BufferChunkBytes = 64 << 20;

    private const string StressShader = @"
cbuffer Params : register(b0) { uint Iterations; uint Seed; uint2 Pad; };
RWStructuredBuffer<uint> OutInt : register(u0);
RWStructuredBuffer<float> OutFloat : register(u1);
[numthreads(256,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    uint x = (id.x * 747796405u + Seed) | 1u;
    float f = 1.0f + (id.x & 255) * 0.0001f;
    uint acc = 0;
    for (uint i = 0; i < Iterations; i++)
    {
        x ^= x << 13; x ^= x >> 17; x ^= x << 5;
        acc = (acc + x * 2654435761u) ^ (acc >> 7);
        f = mad(f, 1.0000001f, 0.0000001f);
        f = mad(f, 0.9999999f, 0.0000002f);
    }
    OutInt[id.x] = acc;
    OutFloat[id.x] = f;
}";

    private const string FillShader = @"
cbuffer Params : register(b0) { uint Count; uint Seed; uint Stride; uint Pad; };
RWStructuredBuffer<uint> Mem : register(u0);
[numthreads(256,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    for (uint i = id.x; i < Count; i += Stride)
    {
        uint v = (i + Seed) * 2654435761u;
        Mem[i] = v ^ (v >> 15);
    }
}";

    private const string VerifyShader = @"
cbuffer Params : register(b0) { uint Count; uint Seed; uint Stride; uint Pad; };
RWStructuredBuffer<uint> Mem : register(u0);
RWStructuredBuffer<uint> Errors : register(u1);
[numthreads(256,1,1)]
void CSMain(uint3 id : SV_DispatchThreadID)
{
    for (uint i = id.x; i < Count; i += Stride)
    {
        uint v = (i + Seed) * 2654435761u;
        if (Mem[i] != (v ^ (v >> 15))) { InterlockedAdd(Errors[0], 1); }
    }
}";

    [StructLayout(LayoutKind.Sequential)]
    private struct Params
    {
        public uint A;
        public uint B;
        public uint C;
        public uint D;
    }

    public static bool IsSoftwareAdapter(AdapterDescription1 desc)
        => (desc.Flags & AdapterFlags.Software) != 0 || desc.VendorId == 0x1414;

    public static List<(IDXGIAdapter1 Adapter, AdapterDescription1 Desc)> EnumerateAdapters()
    {
        var list = new List<(IDXGIAdapter1, AdapterDescription1)>();
        if (DXGI.CreateDXGIFactory1(out IDXGIFactory1? factory).Failure || factory is null)
        {
            return list;
        }

        using (factory)
        {
            for (uint i = 0; factory.EnumAdapters1(i, out IDXGIAdapter1? adapter).Success; i++)
            {
                if (adapter is not null)
                {
                    list.Add((adapter, adapter.Description1));
                }
            }
        }

        return list;
    }

    public static GpuComputeResult Run(
        IDXGIAdapter1 adapter,
        long dedicatedVram,
        long vramCapBytes,
        int stressSeconds,
        Action<double> progress,
        CancellationToken ct)
    {
        var result = new GpuComputeResult();
        try
        {
            if (D3D11.D3D11CreateDevice(
                    adapter,
                    DriverType.Unknown,
                    DeviceCreationFlags.None,
                    new[] { FeatureLevel.Level_11_0 },
                    out ID3D11Device? device,
                    out ID3D11DeviceContext? context).Failure || device is null || context is null)
            {
                result.Failure = "Direct3D 11 device could not be created.";
                return result;
            }

            using (device)
            using (context)
            {
                result.DeviceCreated = true;
                try
                {
                    RunStress(device, context, stressSeconds, result, progress, ct);
                    RunVram(device, context, dedicatedVram, vramCapBytes, result, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    var reason = device.DeviceRemovedReason;
                    result.DeviceRemoved = reason.Failure;
                    result.Failure = result.DeviceRemoved
                        ? $"The GPU driver crashed or was reset ({reason.Code:X8})."
                        : $"{ex.GetType().Name}: {ex.Message}";
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result.Failure = $"{ex.GetType().Name}: {ex.Message}";
        }

        return result;
    }

    private static ID3D11ComputeShader Compile(ID3D11Device device, string source)
    {
        var hr = Compiler.Compile(source, "CSMain", "rigproof", "cs_5_0", out var blob, out var errors);
        if (hr.Failure || blob is null)
        {
            var message = errors is null ? hr.ToString() : Encoding.UTF8.GetString(errors.AsSpan());
            throw new InvalidOperationException($"Shader compile failed: {message}");
        }

        using (blob)
        {
            return device.CreateComputeShader(blob.AsBytes());
        }
    }

    private static ID3D11Buffer StructuredBuffer(ID3D11Device device, int elements, int stride = 4)
        => device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)(elements * stride),
            BindFlags = BindFlags.UnorderedAccess,
            Usage = ResourceUsage.Default,
            MiscFlags = ResourceOptionFlags.BufferStructured,
            StructureByteStride = (uint)stride,
        });

    private static ID3D11UnorderedAccessView Uav(ID3D11Device device, ID3D11Buffer buffer, int elements)
        => device.CreateUnorderedAccessView(buffer, new UnorderedAccessViewDescription
        {
            Format = Format.Unknown,
            ViewDimension = UnorderedAccessViewDimension.Buffer,
            Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = (uint)elements },
        });

    private static ID3D11Buffer Staging(ID3D11Device device, int bytes)
        => device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)bytes,
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
        });

    private static ID3D11Buffer Constants(ID3D11Device device)
        => device.CreateBuffer(new BufferDescription
        {
            ByteWidth = (uint)Marshal.SizeOf<Params>(),
            BindFlags = BindFlags.ConstantBuffer,
            Usage = ResourceUsage.Default,
        });

    private static unsafe void ReadBack(ID3D11DeviceContext context, ID3D11Buffer staging, ID3D11Buffer source, Span<uint> destination)
    {
        context.CopyResource(staging, source);
        var mapped = context.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            new ReadOnlySpan<uint>((void*)mapped.DataPointer, destination.Length).CopyTo(destination);
        }
        finally
        {
            context.Unmap(staging, 0);
        }
    }

    // ---------------------------------------------------------------- ALU stress

    private static void RunStress(ID3D11Device device, ID3D11DeviceContext context, int seconds, GpuComputeResult result, Action<double> progress, CancellationToken ct)
    {
        using var shader = Compile(device, StressShader);
        using var outInt = StructuredBuffer(device, Threads);
        using var outFloat = StructuredBuffer(device, Threads);
        using var uavInt = Uav(device, outInt, Threads);
        using var uavFloat = Uav(device, outFloat, Threads);
        using var stageInt = Staging(device, Threads * 4);
        using var stageFloat = Staging(device, Threads * 4);
        using var cb = Constants(device);

        var ints = new uint[Threads];
        var floats = new uint[Threads];
        var refInts = new uint[Threads];
        var refFloats = new uint[Threads];
        const uint seed = 0x1234567;

        double Dispatch(uint iterations)
        {
            var p = new Params { A = iterations, B = seed };
            context.UpdateSubresource(in p, cb);
            context.CSSetShader(shader);
            context.CSSetConstantBuffer(0, cb);
            context.CSSetUnorderedAccessViews(0, new[] { uavInt, uavFloat });
            var sw = Stopwatch.StartNew();
            context.Dispatch(Groups, 1, 1);
            ReadBack(context, stageInt, outInt, ints);
            ReadBack(context, stageFloat, outFloat, floats);
            return sw.Elapsed.TotalSeconds;
        }

        // Find an iteration count that makes one dispatch about 60 ms, well under the 2 s driver watchdog.
        uint iterationCount = 256;
        Dispatch(64);
        for (var step = 0; step < 14; step++)
        {
            var t = Dispatch(iterationCount);
            if (t >= 0.05)
            {
                break;
            }

            iterationCount = (uint)Math.Min(uint.MaxValue / 4, iterationCount * (t < 0.005 ? 8UL : 2UL));
        }

        // Reference run, checked against the CPU on a sample of threads.
        var firstTime = Dispatch(iterationCount);
        Array.Copy(ints, refInts, Threads);
        Array.Copy(floats, refFloats, Threads);
        for (uint id = 0; id < CpuVerifyThreads; id++)
        {
            if (CpuReference(id, seed, iterationCount) != refInts[id])
            {
                result.CpuMismatches++;
            }
        }

        var perSecond = new List<double>();
        var clock = Stopwatch.StartNew();
        var nextTick = 1.0;
        long done = 0;
        long doneInSecond = 0;
        while (clock.Elapsed.TotalSeconds < seconds)
        {
            ct.ThrowIfCancellationRequested();
            Dispatch(iterationCount);
            done++;
            doneInSecond++;
            for (var i = 0; i < Threads; i++)
            {
                if (ints[i] != refInts[i] || floats[i] != refFloats[i])
                {
                    result.ComputeErrors++;
                }
            }

            if (clock.Elapsed.TotalSeconds >= nextTick)
            {
                perSecond.Add(doneInSecond);
                doneInSecond = 0;
                nextTick += 1.0;
                progress(Math.Min(1, clock.Elapsed.TotalSeconds / seconds) * 0.8);
            }
        }

        var elapsed = Math.Max(0.001, clock.Elapsed.TotalSeconds);
        var perDispatch = elapsed / Math.Max(1, done);
        result.Dispatches = done;
        // Per thread per iteration: roughly 9 integer ops and 4 float ops (two mads).
        result.IntGops = (double)Threads * iterationCount * 9 / Math.Max(perDispatch, firstTime * 0.5) / 1e9;
        result.FloatGflops = (double)Threads * iterationCount * 4 / Math.Max(perDispatch, firstTime * 0.5) / 1e9;
        result.Throughput = perSecond.ToArray();
    }

    private static uint CpuReference(uint id, uint seed, uint iterations)
    {
        var x = (id * 747796405u + seed) | 1u;
        uint acc = 0;
        for (uint i = 0; i < iterations; i++)
        {
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            acc = (acc + x * 2654435761u) ^ (acc >> 7);
        }

        return acc;
    }

    // ---------------------------------------------------------------- VRAM

    private static void RunVram(ID3D11Device device, ID3D11DeviceContext context, long dedicated, long cap, GpuComputeResult result, CancellationToken ct)
    {
        // Dedicated cards: up to 60% of VRAM. Integrated GPUs share system RAM, so keep that small.
        var target = dedicated >= (1L << 30) ? (long)(dedicated * 0.6) : 256L << 20;
        target = Math.Min(target, cap);
        var chunks = (int)(target / BufferChunkBytes);
        if (chunks < 1)
        {
            return;
        }

        const int elementsPerChunk = BufferChunkBytes / 4;
        using var fillShader = Compile(device, FillShader);
        using var verifyShader = Compile(device, VerifyShader);
        using var errorBuffer = StructuredBuffer(device, 1);
        using var errorUav = Uav(device, errorBuffer, 1);
        using var errorStage = Staging(device, 4);
        using var cb = Constants(device);

        var buffers = new List<(ID3D11Buffer Buffer, ID3D11UnorderedAccessView View)>();
        try
        {
            for (var i = 0; i < chunks; i++)
            {
                try
                {
                    var b = StructuredBuffer(device, elementsPerChunk);
                    buffers.Add((b, Uav(device, b, elementsPerChunk)));
                }
                catch (Exception ex) when (ex is SharpGen.Runtime.SharpGenException or OutOfMemoryException)
                {
                    break;
                }
            }

            if (buffers.Count == 0)
            {
                return;
            }

            var errors = new uint[1];
            const uint stride = GroupSize * 256;
            foreach (var seed in new uint[] { 0x9E3779B1, 0x7F4A7C15 })
            {
                for (var i = 0; i < buffers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = new Params { A = elementsPerChunk, B = seed + (uint)i, C = stride };
                    context.UpdateSubresource(in p, cb);
                    context.CSSetConstantBuffer(0, cb);
                    context.CSSetShader(fillShader);
                    context.CSSetUnorderedAccessViews(0, new[] { buffers[i].View });
                    context.Dispatch(256, 1, 1);
                }

                context.Flush();
                for (var i = 0; i < buffers.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var p = new Params { A = elementsPerChunk, B = seed + (uint)i, C = stride };
                    context.UpdateSubresource(in p, cb);
                    context.CSSetConstantBuffer(0, cb);
                    context.CSSetShader(verifyShader);
                    context.CSSetUnorderedAccessViews(0, new[] { buffers[i].View, errorUav });
                    context.Dispatch(256, 1, 1);
                }

                ReadBack(context, errorStage, errorBuffer, errors);
                result.VramErrors = errors[0];
            }

            result.VramTestedBytes = (long)buffers.Count * BufferChunkBytes;
        }
        finally
        {
            foreach (var (buffer, view) in buffers)
            {
                view.Dispose();
                buffer.Dispose();
            }
        }
    }
}
