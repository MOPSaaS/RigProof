using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>The standard test lineup, in execution order. Cheap inventory first, heavy stress in the middle.</summary>
public static class DefaultTests
{
    public static IReadOnlyList<IHealthTest> Create() => new IHealthTest[]
    {
        new SystemInfoTest(),
        new DevicesTest(),
        new EventLogTest(),
        new BatteryTest(),
        new StorageTest(),
        new MemoryTest(),
        new CpuTest(),
        new GpuTest(),
        new AudioTest(),
        new BluetoothTest(),
        new WifiTest(),
        new NetworkTest(),
    };
}
