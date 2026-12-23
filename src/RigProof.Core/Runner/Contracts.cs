using RigProof.Core.Infrastructure;
using RigProof.Core.Models;

namespace RigProof.Core.Runner;

/// <summary>One component test. Implementations fill <paramref name="result"/> and must honour cancellation.</summary>
public interface IHealthTest
{
    string Id { get; }
    string Title { get; }

    /// <summary>
    /// Relative cost used to weight the overall progress bar. Roughly "seconds in a standard run".
    /// </summary>
    int Weight { get; }

    Task RunAsync(TestContext context, ComponentResult result, CancellationToken cancellationToken);
}

/// <summary>Receives live feedback from a running test.</summary>
public interface ITestProgress
{
    /// <summary>Short sentence describing what is happening right now.</summary>
    void Status(string message);

    /// <summary>Fraction (0..1) of the current test that is done.</summary>
    void Fraction(double value);
}

public sealed class NullProgress : ITestProgress
{
    public static readonly NullProgress Instance = new();
    public void Status(string message) { }
    public void Fraction(double value) { }
}

/// <summary>Tunable durations and sizes for one <see cref="TestProfile"/>.</summary>
public sealed record ProfileSettings
{
    public int CpuBenchSeconds { get; init; }
    public int CpuStressSeconds { get; init; }
    public long MemoryMaxTestBytes { get; init; }
    public int MemoryPasses { get; init; }
    public long StorageFileBytes { get; init; }
    public int StorageRandomSeconds { get; init; }
    public int SurfaceSamples { get; init; }
    public int GpuSeconds { get; init; }
    public int BluetoothScanSeconds { get; init; }
    public int NetworkPings { get; init; }
    public long DownloadBytes { get; init; }

    public static ProfileSettings For(TestProfile profile) => profile switch
    {
        TestProfile.Quick => new ProfileSettings
        {
            CpuBenchSeconds = 2,
            CpuStressSeconds = 15,
            MemoryMaxTestBytes = 1L << 30,
            MemoryPasses = 2,
            StorageFileBytes = 256L << 20,
            StorageRandomSeconds = 2,
            SurfaceSamples = 100,
            GpuSeconds = 8,
            BluetoothScanSeconds = 5,
            NetworkPings = 10,
            DownloadBytes = 10_000_000,
        },
        TestProfile.Thorough => new ProfileSettings
        {
            CpuBenchSeconds = 5,
            CpuStressSeconds = 120,
            MemoryMaxTestBytes = 8L << 30,
            MemoryPasses = 8,
            StorageFileBytes = 4L << 30,
            StorageRandomSeconds = 6,
            SurfaceSamples = 1000,
            GpuSeconds = 60,
            BluetoothScanSeconds = 10,
            NetworkPings = 30,
            DownloadBytes = 100_000_000,
        },
        _ => new ProfileSettings
        {
            CpuBenchSeconds = 3,
            CpuStressSeconds = 40,
            MemoryMaxTestBytes = 3L << 30,
            MemoryPasses = 4,
            StorageFileBytes = 1L << 30,
            StorageRandomSeconds = 3,
            SurfaceSamples = 300,
            GpuSeconds = 20,
            BluetoothScanSeconds = 7,
            NetworkPings = 20,
            DownloadBytes = 25_000_000,
        },
    };
}

/// <summary>Shared state and services handed to every test in a run.</summary>
public sealed class TestContext
{
    public TestContext(TestProfile profile, ITestProgress progress, bool allowInternet)
    {
        Profile = profile;
        Settings = ProfileSettings.For(profile);
        Progress = progress;
        AllowInternet = allowInternet;
        IsElevated = Privileges.IsElevated();
        Thermal = new ThermalMonitor();
    }

    public TestProfile Profile { get; }
    public ProfileSettings Settings { get; }
    public ITestProgress Progress { get; }
    public bool AllowInternet { get; }
    public bool IsElevated { get; }
    public ThermalMonitor Thermal { get; }
    public MachineIdentity Machine { get; } = new();
}
