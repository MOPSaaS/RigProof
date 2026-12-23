using System.Runtime.InteropServices;
using System.Text;

namespace RigProof.Core.Interop;

/// <summary>A visible Wi-Fi access point.</summary>
public sealed record WifiNetwork(string Ssid, int RssiDbm, int QualityPercent, double FrequencyGhz, int PhyType);

/// <summary>The current Wi-Fi connection of one adapter.</summary>
public sealed record WifiConnection(string Ssid, int SignalPercent, long RxKbps, long TxKbps, int PhyType);

public sealed record WifiInterface(Guid Id, string Description, int State);

/// <summary>
/// Minimal wrapper over the Windows Native Wifi API (wlanapi.dll). Used instead of "netsh" because its output
/// changes with the Windows display language.
/// </summary>
public sealed class WlanApi : IDisposable
{
    private const uint ClientVersion = 2;
    private const int OpcodeCurrentConnection = 7;
    private const int BssEntrySize = 360;
    private IntPtr _handle;

    private WlanApi(IntPtr handle) => _handle = handle;

    public static WlanApi? TryOpen()
    {
        try
        {
            return WlanOpenHandle(ClientVersion, IntPtr.Zero, out _, out var handle) == 0 ? new WlanApi(handle) : null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    public List<WifiInterface> Interfaces()
    {
        var list = new List<WifiInterface>();
        if (WlanEnumInterfaces(_handle, IntPtr.Zero, out var p) != 0)
        {
            return list;
        }

        try
        {
            var count = Marshal.ReadInt32(p, 0);
            for (var i = 0; i < count; i++)
            {
                var o = 8 + i * 532;
                var guidBytes = new byte[16];
                Marshal.Copy(p + o, guidBytes, 0, 16);
                var description = Marshal.PtrToStringUni(p + o + 16, 256).Split('\0')[0];
                list.Add(new WifiInterface(new Guid(guidBytes), description, Marshal.ReadInt32(p, o + 528)));
            }
        }
        finally
        {
            WlanFreeMemory(p);
        }

        return list;
    }

    /// <summary>Asks the adapter to scan. Returns the Win32 error code (0 on success, 5 if access was denied).</summary>
    public uint Scan(Guid id) => WlanScan(_handle, ref id, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);

    public List<WifiNetwork> VisibleNetworks(Guid id)
    {
        var result = new List<WifiNetwork>();
        if (WlanGetNetworkBssList(_handle, ref id, IntPtr.Zero, 3, false, IntPtr.Zero, out var p) != 0)
        {
            return result;
        }

        try
        {
            var count = Marshal.ReadInt32(p, 4);
            for (var i = 0; i < count; i++)
            {
                var o = 8 + i * BssEntrySize;
                var ssidLen = Math.Min(32, Marshal.ReadInt32(p, o));
                var ssidBytes = new byte[ssidLen];
                Marshal.Copy(p + o + 4, ssidBytes, 0, ssidLen);
                result.Add(new WifiNetwork(
                    Encoding.UTF8.GetString(ssidBytes),
                    Marshal.ReadInt32(p, o + 56),
                    Marshal.ReadInt32(p, o + 60),
                    Marshal.ReadInt32(p, o + 92) / 1_000_000.0,
                    Marshal.ReadInt32(p, o + 52)));
            }
        }
        finally
        {
            WlanFreeMemory(p);
        }

        return result;
    }

    public WifiConnection? CurrentConnection(Guid id)
    {
        if (WlanQueryInterface(_handle, ref id, OpcodeCurrentConnection, IntPtr.Zero, out _, out var p, IntPtr.Zero) != 0)
        {
            return null;
        }

        try
        {
            if (Marshal.ReadInt32(p, 0) != 1)
            {
                return null;
            }

            var ssidLen = Math.Min(32, Marshal.ReadInt32(p, 520));
            var ssidBytes = new byte[ssidLen];
            Marshal.Copy(p + 524, ssidBytes, 0, ssidLen);
            return new WifiConnection(
                Encoding.UTF8.GetString(ssidBytes),
                Marshal.ReadInt32(p, 576),
                Marshal.ReadInt32(p, 580),
                Marshal.ReadInt32(p, 584),
                Marshal.ReadInt32(p, 568));
        }
        finally
        {
            WlanFreeMemory(p);
        }
    }

    public static string PhyName(int phy) => phy switch
    {
        4 => "802.11a",
        5 => "802.11b",
        6 => "802.11g",
        7 => "Wi-Fi 4 (802.11n)",
        8 => "Wi-Fi 5 (802.11ac)",
        9 => "WiGig (802.11ad)",
        10 => "Wi-Fi 6 (802.11ax)",
        11 => "Wi-Fi 7 (802.11be)",
        _ => "unknown",
    };

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            WlanCloseHandle(_handle, IntPtr.Zero);
            _handle = IntPtr.Zero;
        }
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr memory);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanScan(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr ssid, IntPtr ie, IntPtr reserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetNetworkBssList(
        IntPtr clientHandle, ref Guid interfaceGuid, IntPtr ssid, uint bssType,
        [MarshalAs(UnmanagedType.Bool)] bool securityEnabled, IntPtr reserved, out IntPtr bssList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(
        IntPtr clientHandle, ref Guid interfaceGuid, int opCode, IntPtr reserved, out uint dataSize, out IntPtr data, IntPtr opcodeValueType);
}
