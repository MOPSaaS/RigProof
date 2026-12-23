using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Runner;

namespace RigProof.Core.Tests;

/// <summary>
/// Identity and "paperwork" checks: model and serial, Windows licence, corporate locks, power state.
/// Runs first because it tells later tests whether this is a laptop.
/// </summary>
public sealed class SystemInfoTest : IHealthTest
{
    private static readonly HashSet<int> LaptopChassis = new() { 8, 9, 10, 14, 30, 31, 32 };

    private static readonly string[] PlaceholderSerials =
    {
        "to be filled by o.e.m.", "default string", "system serial number", "none", "n/a", "0", "123456789", "not specified",
    };

    public string Id => "system";
    public string Title => "System & Windows";
    public int Weight => 4;

    public Task RunAsync(TestContext ctx, ComponentResult result, CancellationToken ct)
    {
        ctx.Progress.Status("Reading system identity");

        var cs = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_ComputerSystem").FirstOrDefault();
        var bios = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_BIOS").FirstOrDefault();
        var board = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_BaseBoard").FirstOrDefault();
        var os = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_OperatingSystem").FirstOrDefault();
        var enclosure = Wmi.Query(Wmi.Cimv2, "SELECT * FROM Win32_SystemEnclosure").FirstOrDefault();

        var manufacturer = cs?.Str("Manufacturer") ?? "Unknown";
        var model = cs?.Str("Model") ?? "Unknown";
        var serial = bios?.Str("SerialNumber") ?? string.Empty;
        var osCaption = (os?.Str("Caption") ?? "Windows").Replace("Microsoft ", string.Empty);
        var osBuild = (int)(os?.Long("BuildNumber") ?? 0);

        var chassisTypes = enclosure?.TryGet("ChassisTypes") as ushort[] ?? Array.Empty<ushort>();
        var isLaptop = chassisTypes.Any(c => LaptopChassis.Contains(c)) || cs?.Long("PCSystemType") == 2;

        var m = ctx.Machine;
        m.Manufacturer = manufacturer;
        m.Model = model;
        m.SerialNumber = string.IsNullOrWhiteSpace(serial) ? "Unknown" : serial;
        m.OperatingSystem = $"{osCaption} (build {osBuild})";
        m.IsLaptop = isLaptop;

        result.AddMetric("Manufacturer", manufacturer);
        result.AddMetric("Model", model);
        result.AddMetric("Form factor", isLaptop ? "Laptop / portable" : "Desktop / other");
        result.AddMetric("Serial number", m.SerialNumber);
        if (board is not null)
        {
            result.AddMetric("Motherboard", $"{board.Str("Manufacturer")} {board.Str("Product")}".Trim());
        }

        result.AddMetric("BIOS", $"{bios?.Str("Manufacturer")} {bios?.Str("SMBIOSBIOSVersion")}".Trim());
        var biosDate = bios?.Date("ReleaseDate");
        if (biosDate is not null)
        {
            result.AddMetric("BIOS date", biosDate.Value.ToString("yyyy-MM-dd"));
        }

        result.AddMetric("Windows", $"{osCaption}, build {osBuild}, {os?.Str("OSArchitecture")}");

        ct.ThrowIfCancellationRequested();
        CheckSerial(result, serial, isLaptop);
        CheckWindowsAge(result, os);
        CheckWindowsSupport(result, osBuild);
        CheckActivation(result);
        CheckManagement(result, cs);
        CheckFirmware(result, biosDate);
        CheckPower(result, isLaptop);

        result.Summary = $"{manufacturer} {model}".Trim();
        return Task.CompletedTask;
    }

    private static void CheckSerial(ComponentResult result, string serial, bool isLaptop)
    {
        var s = serial.Trim().ToLowerInvariant();
        var placeholder = s.Length == 0 || PlaceholderSerials.Contains(s) || s.All(c => c == '0' || c == 'f' || c == '-');
        if (!placeholder)
        {
            return;
        }

        result.AddFinding(
            isLaptop ? Severity.Warning : Severity.Info,
            "No real serial number in firmware",
            "The BIOS reports a blank or placeholder serial number.",
            isLaptop
                ? "On a branded laptop this often means the motherboard was replaced. Ask why, and check the label on the case."
                : "Normal for home-built desktops. On a branded desktop, ask why.");
    }

    private static void CheckWindowsAge(ComponentResult result, System.Management.ManagementObject? os)
    {
        var installed = os?.Date("InstallDate");
        var lastBoot = os?.Date("LastBootUpTime");
        if (installed is not null)
        {
            var age = DateTime.Now - installed.Value;
            result.AddMetric("Windows installed", $"{installed.Value:yyyy-MM-dd} ({Fmt.Duration(age)} ago)");
            if (age.TotalDays < 14)
            {
                result.AddFinding(
                    Severity.Info,
                    "Windows was installed very recently",
                    $"The current Windows install is only {(int)age.TotalDays} days old.",
                    "Common for resale (the seller reset the PC). It also means event log history is short, so ask about its past.");
            }
        }

        if (lastBoot is not null)
        {
            result.AddMetric("Last boot", $"{lastBoot.Value:yyyy-MM-dd HH:mm} (up {Fmt.Duration(DateTime.Now - lastBoot.Value)})");
        }
    }

    private static void CheckWindowsSupport(ComponentResult result, int build)
    {
        if (build is > 0 and < 22000)
        {
            result.AddFinding(
                Severity.Warning,
                "Windows 10 is out of support",
                "Windows 10 stopped receiving free security updates in October 2025.",
                "Check the machine can upgrade to Windows 11 (TPM 2.0, Secure Boot and a supported CPU) before paying full price.");
        }
    }

    private static void CheckActivation(ComponentResult result)
    {
        var rows = Wmi.Query(
            Wmi.Cimv2,
            "SELECT Name, LicenseStatus FROM SoftwareLicensingProduct WHERE PartialProductKey IS NOT NULL AND Name LIKE 'Windows%'");
        if (rows.Count == 0)
        {
            result.AddMetric("Windows activation", "Unknown");
            return;
        }

        var status = rows.Select(r => r.Long("LicenseStatus")).Max();
        // 1 = Licensed. Anything else means not activated, in grace period, or flagged.
        if (status == 1)
        {
            result.AddMetric("Windows activation", "Activated");
        }
        else
        {
            result.AddMetric("Windows activation", "NOT activated");
            result.AddFinding(
                Severity.Warning,
                "Windows is not activated",
                "The installed Windows licence is not in an activated state.",
                "A new licence costs money. Check whether the machine has a digital licence tied to the hardware, and factor the price in.");
        }
    }

    private static void CheckManagement(ComponentResult result, System.Management.ManagementObject? cs)
    {
        var partOfDomain = cs?.Bool("PartOfDomain") == true;
        if (partOfDomain)
        {
            result.AddFinding(
                Severity.Warning,
                "Joined to a company domain",
                $"This PC is joined to the domain \"{cs?.Str("Domain")}\".",
                "Ex-corporate machines may carry policies or remote management. Make sure the seller removes it from the domain before you pay.");
        }

        try
        {
            using var joinInfo = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\CloudDomainJoin\JoinInfo");
            if (joinInfo is { SubKeyCount: > 0 })
            {
                result.AddFinding(
                    Severity.Warning,
                    "Joined to a work or school account (Entra ID)",
                    "The device is registered to an organisation's cloud directory.",
                    "The organisation can lock or wipe it remotely. Ask the seller to remove the device from the organisation first.");
            }

            using var enrollments = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Enrollments");
            if (enrollments is not null)
            {
                foreach (var name in enrollments.GetSubKeyNames())
                {
                    using var key = enrollments.OpenSubKey(name);
                    var provider = key?.GetValue("ProviderID") as string;
                    // Windows ships built-in "Local/Cloud/Deploy Authority" entries. A genuine MDM enrolment also
                    // records who enrolled it (a user principal name) or the management server's discovery URL.
                    var hasOwner = !string.IsNullOrWhiteSpace(key?.GetValue("UPN") as string)
                        || !string.IsNullOrWhiteSpace(key?.GetValue("DiscoveryServiceFullURL") as string);
                    var builtIn = provider is not null
                        && (provider.EndsWith(" Authority", StringComparison.OrdinalIgnoreCase)
                            || provider.Equals("Local_MDM", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrWhiteSpace(provider) && !builtIn && hasOwner)
                    {
                        result.AddFinding(
                            Severity.Warning,
                            "Enrolled in device management (MDM)",
                            $"A management provider is registered on this PC: {provider}.",
                            "The organisation may be able to lock or wipe it. Make sure it is released before buying.");
                        break;
                    }
                }
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            // Unreadable: skip silently, this check is best effort.
        }
    }

    private static void CheckFirmware(ComponentResult result, DateTime? biosDate)
    {
        var firmware = GetFirmwareType(out var firmwareType) ? (int)firmwareType : 0;
        var secureBoot = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\SecureBoot\State", "UEFISecureBootEnabled", null) as int?;
        result.AddMetric("Boot mode", firmware switch { 1 => "Legacy BIOS", 2 => "UEFI", _ => "Unknown" });
        result.AddMetric("Secure Boot", secureBoot switch { 1 => "On", 0 => "Off", _ => "Not supported / unknown" });

        var tpm = Wmi.Query(@"root\cimv2\Security\MicrosoftTpm", "SELECT * FROM Win32_Tpm").FirstOrDefault();
        if (tpm is not null)
        {
            result.AddMetric("TPM", tpm.Bool("IsEnabled_InitialValue") ? $"Enabled (spec {tpm.Str("SpecVersion").Split(',')[0]})" : "Present but disabled");
        }

        if (biosDate is not null && (DateTime.Now - biosDate.Value).TotalDays > 365 * 8)
        {
            result.AddFinding(
                Severity.Info,
                "Old BIOS",
                $"The firmware dates from {biosDate.Value:yyyy}.",
                "Not a fault, but newer CPUs and security fixes may need a BIOS update. Check the maker's support page.");
        }
    }

    private static void CheckPower(ComponentResult result, bool isLaptop)
    {
        if (GetSystemPowerStatus(out var status) && isLaptop && status.ACLineStatus == 0)
        {
            result.AddFinding(
                Severity.Warning,
                "Running on battery",
                "The AC adapter is not connected, so the CPU and GPU will be limited and results will look worse than they are.",
                "Plug in the charger and run the test again.");
        }

        var scheme = ProcessRunner.Run("powercfg", "/getactivescheme") ?? string.Empty;
        var guid = Regex.Match(scheme, @"[0-9a-fA-F]{8}-(?:[0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}").Value;
        if (guid.Equals("a1841308-3541-4fab-bc81-f71556f20b4a", StringComparison.OrdinalIgnoreCase))
        {
            result.AddFinding(
                Severity.Warning,
                "Windows is on the Power saver plan",
                "Power saver caps CPU speed, so performance numbers will understate the hardware.",
                "Switch to Balanced or High performance and run the test again.");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    /// <summary>1 = legacy BIOS, 2 = UEFI.</summary>
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFirmwareType(out uint firmwareType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
