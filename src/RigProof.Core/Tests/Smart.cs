using RigProof.Core.Models;

namespace RigProof.Core.Tests;

/// <summary>One S.M.A.R.T. attribute from an ATA drive.</summary>
public sealed record SmartAttribute(byte Id, byte Value, byte Worst, ulong Raw);

/// <summary>A conclusion drawn from S.M.A.R.T. data.</summary>
public sealed record SmartFinding(Severity Severity, string Title, string Detail, string? Advice = null);

/// <summary>Parses raw ATA S.M.A.R.T. data and turns it into plain-language findings.</summary>
public static class SmartAnalyzer
{
    private const int HeaderBytes = 2;
    private const int EntryBytes = 12;
    private const int MaxEntries = 30;

    /// <summary>Parses the 362-byte "VendorSpecific" block returned by MSStorageDriver_ATAPISmartData.</summary>
    public static List<SmartAttribute> Parse(byte[] vendorSpecific)
    {
        var list = new List<SmartAttribute>();
        for (var i = 0; i < MaxEntries; i++)
        {
            var offset = HeaderBytes + i * EntryBytes;
            if (offset + EntryBytes > vendorSpecific.Length)
            {
                break;
            }

            var id = vendorSpecific[offset];
            if (id == 0)
            {
                continue;
            }

            ulong raw = 0;
            for (var b = 5; b >= 0; b--)
            {
                raw = (raw << 8) | vendorSpecific[offset + 5 + b];
            }

            list.Add(new SmartAttribute(id, vendorSpecific[offset + 3], vendorSpecific[offset + 4], raw));
        }

        return list;
    }

    public static long? PowerOnHours(IReadOnlyList<SmartAttribute> attributes)
    {
        var a = attributes.FirstOrDefault(x => x.Id == 9);
        if (a is null)
        {
            return null;
        }

        var hours = (long)(a.Raw & 0xFFFFFFFFUL);
        return hours is > 0 and < 500_000 ? hours : null;
    }

    public static int? TemperatureCelsius(IReadOnlyList<SmartAttribute> attributes)
    {
        var a = attributes.FirstOrDefault(x => x.Id == 194) ?? attributes.FirstOrDefault(x => x.Id == 190);
        if (a is null)
        {
            return null;
        }

        var t = (int)(a.Raw & 0xFF);
        return t is > 0 and < 120 ? t : null;
    }

    /// <summary>Percent of rated SSD life remaining, if the drive exposes it.</summary>
    public static int? LifeRemainingPercent(IReadOnlyList<SmartAttribute> attributes)
    {
        foreach (var id in new byte[] { 231, 233, 177, 202, 169 })
        {
            var a = attributes.FirstOrDefault(x => x.Id == id);
            if (a is { Value: > 0 and <= 100 })
            {
                return a.Value;
            }
        }

        return null;
    }

    public static IEnumerable<SmartFinding> Assess(IReadOnlyList<SmartAttribute> attributes, bool isSsd)
    {
        ulong Raw(byte id) => attributes.FirstOrDefault(a => a.Id == id)?.Raw ?? 0;

        var reallocated = Raw(5);
        if (reallocated > 0)
        {
            yield return new SmartFinding(
                reallocated >= 50 ? Severity.Critical : Severity.Warning,
                $"{reallocated} reallocated sector(s)",
                "The drive has already given up on some areas and swapped in spares.",
                "A few can sit stable for years, but the count only grows. Treat the drive as living on borrowed time.");
        }

        var pending = Raw(197) & 0xFFFFFFFF;
        if (pending > 0)
        {
            yield return new SmartFinding(
                Severity.Critical,
                $"{pending} unstable sector(s) waiting to be remapped",
                "These are areas the drive could not read reliably right now.",
                "Active surface damage. Avoid this drive or insist it is replaced.");
        }

        var uncorrectable = Raw(198) & 0xFFFFFFFF;
        if (uncorrectable > 0)
        {
            yield return new SmartFinding(
                Severity.Critical,
                $"{uncorrectable} offline uncorrectable sector(s)",
                "Data in those sectors could not be recovered during the drive's own scans.",
                "A failing drive. Do not trust it with data.");
        }

        var reported = Raw(187) & 0xFFFF;
        if (reported > 0)
        {
            yield return new SmartFinding(
                reported >= 10 ? Severity.Critical : Severity.Warning,
                $"{reported} uncorrectable read error(s) reported",
                "The drive reported read errors it could not fix.");
        }

        var crc = Raw(199) & 0xFFFF;
        if (crc > 0)
        {
            yield return new SmartFinding(
                crc >= 100 ? Severity.Warning : Severity.Info,
                $"{crc} interface (CRC) error(s)",
                "Data was corrupted on the cable between the drive and the board and had to be resent.",
                "Often a loose or bad SATA cable or connector, not the drive itself.");
        }

        if (isSsd && LifeRemainingPercent(attributes) is { } life)
        {
            if (life < 10)
            {
                yield return new SmartFinding(Severity.Critical, $"SSD has {life}% of its life left", "It is almost fully worn out.", "Expect failure soon. Do not buy at full price.");
            }
            else if (life < 30)
            {
                yield return new SmartFinding(Severity.Warning, $"SSD has {life}% of its life left", "Well worn, with limited writes remaining.");
            }
        }

        var hours = PowerOnHours(attributes);
        var limit = isSsd ? 40_000 : 30_000;
        if (hours is { } h && h >= limit)
        {
            yield return new SmartFinding(
                Severity.Warning,
                $"Very high power-on time ({h:N0} hours, about {h / 8760.0:0.#} years)",
                "The drive has been running a long time.",
                "Higher chance of failure from here on. Make sure there is a backup plan.");
        }
    }
}
