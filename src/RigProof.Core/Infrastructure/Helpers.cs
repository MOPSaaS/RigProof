using System.Globalization;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace RigProof.Core.Infrastructure;

/// <summary>Thin, failure-tolerant wrapper over WMI. A failed query yields an empty sequence.</summary>
public static class Wmi
{
    public const string Cimv2 = @"root\cimv2";
    public const string Storage = @"root\Microsoft\Windows\Storage";
    public const string RootWmi = @"root\wmi";

    /// <summary>Runs a query and materialises the rows. Never throws; returns an empty list on failure.</summary>
    public static List<ManagementObject> Query(string scope, string query)
    {
        var rows = new List<ManagementObject>();
        try
        {
            using var searcher = new ManagementObjectSearcher(scope, query);
            foreach (var o in searcher.Get())
            {
                rows.Add((ManagementObject)o);
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or COMException or InvalidOperationException)
        {
            // Class missing, access denied or provider not available. Callers treat "no rows" as "unknown".
        }

        return rows;
    }

    public static string Str(this ManagementBaseObject o, string name)
        => TryGet(o, name)?.ToString()?.Trim() ?? string.Empty;

    public static long Long(this ManagementBaseObject o, string name, long fallback = 0)
    {
        var v = TryGet(o, name);
        return v is null ? fallback : Convert.ToInt64(v, CultureInfo.InvariantCulture);
    }

    public static double Dbl(this ManagementBaseObject o, string name, double fallback = 0)
    {
        var v = TryGet(o, name);
        return v is null ? fallback : Convert.ToDouble(v, CultureInfo.InvariantCulture);
    }

    public static bool Bool(this ManagementBaseObject o, string name)
    {
        var v = TryGet(o, name);
        return v is bool b && b;
    }

    public static bool Has(this ManagementBaseObject o, string name) => TryGet(o, name) is not null;

    public static object? TryGet(this ManagementBaseObject o, string name)
    {
        try
        {
            return o[name];
        }
        catch (ManagementException)
        {
            return null;
        }
    }

    /// <summary>Parses a CIM datetime (yyyymmddHHMMSS.ffffff+UUU) or returns null.</summary>
    public static DateTime? Date(this ManagementBaseObject o, string name)
    {
        var s = TryGet(o, name)?.ToString();
        if (string.IsNullOrWhiteSpace(s))
        {
            return null;
        }

        try
        {
            return ManagementDateTimeConverter.ToDateTime(s);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}

public static class Privileges
{
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>Human friendly number formatting. Always invariant culture so reports are stable.</summary>
public static class Fmt
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Bytes(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        var i = 0;
        while (bytes >= 1024 && i < units.Length - 1)
        {
            bytes /= 1024;
            i++;
        }

        return i == 0 ? $"{bytes:0} {units[i]}" : string.Create(Inv, $"{bytes:0.##} {units[i]}");
    }

    /// <summary>Decimal (marketing) size, which is what drive labels use: 1 TB = 10^12 bytes.</summary>
    public static string DiskSize(double bytes)
    {
        if (bytes >= 1e12)
        {
            return string.Create(Inv, $"{bytes / 1e12:0.##} TB");
        }

        return string.Create(Inv, $"{bytes / 1e9:0.#} GB");
    }

    public static string Rate(double bytesPerSecond) => string.Create(Inv, $"{bytesPerSecond / 1e6:0.#} MB/s");

    public static string Num(double value, string format = "0.#") => value.ToString(format, Inv);

    public static string Ms(double ms) => ms >= 100 ? string.Create(Inv, $"{ms:0} ms") : string.Create(Inv, $"{ms:0.0#} ms");

    public static string Duration(TimeSpan span)
    {
        if (span.TotalDays >= 1)
        {
            return string.Create(Inv, $"{(int)span.TotalDays} d {span.Hours} h");
        }

        if (span.TotalHours >= 1)
        {
            return string.Create(Inv, $"{(int)span.TotalHours} h {span.Minutes} min");
        }

        return string.Create(Inv, $"{(int)span.TotalMinutes} min {span.Seconds} s");
    }
}

/// <summary>
/// Reads ACPI thermal zones. This is a coarse board or CPU-package reading and is not available on every
/// machine, but it needs no kernel driver. A zone that never moves is treated as not live.
/// </summary>
public sealed class ThermalMonitor
{
    private readonly List<double> _samples = new();
    private bool _sourceUnavailable;

    public double? Peak => _samples.Count == 0 ? null : _samples.Max();
    public double? Minimum => _samples.Count == 0 ? null : _samples.Min();

    /// <summary>True when readings changed during the run, meaning the sensor is real.</summary>
    public bool IsLive => _samples.Count > 3 && Peak - Minimum >= 1.0;

    public int SampleCount => _samples.Count;

    public void Reset() => _samples.Clear();

    /// <summary>Takes one reading (hottest zone) and records it. Returns null if unavailable.</summary>
    public double? Sample()
    {
        if (_sourceUnavailable)
        {
            return null;
        }

        var best = ReadHottestZone();
        if (best is null)
        {
            _sourceUnavailable = true;
            return null;
        }

        _samples.Add(best.Value);
        return best;
    }

    private static double? ReadHottestZone()
    {
        double? hottest = null;
        foreach (var row in Wmi.Query(Wmi.Cimv2, "SELECT Temperature FROM Win32_PerfFormattedData_Counters_ThermalZoneInformation"))
        {
            var kelvin = row.Dbl("Temperature");
            var celsius = kelvin - 273.15;
            if (celsius is > 0 and < 150 && (hottest is null || celsius > hottest))
            {
                hottest = celsius;
            }
        }

        if (hottest is not null)
        {
            return hottest;
        }

        foreach (var row in Wmi.Query(Wmi.RootWmi, "SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"))
        {
            var celsius = row.Dbl("CurrentTemperature") / 10.0 - 273.15;
            if (celsius is > 0 and < 150 && (hottest is null || celsius > hottest))
            {
                hottest = celsius;
            }
        }

        return hottest;
    }
}
