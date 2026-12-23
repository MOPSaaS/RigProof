using RigProof.Core.Models;
using RigProof.Core.Tests;

namespace RigProof.Core.Tests.Unit;

public class SmartAnalyzerTests
{
    /// <summary>Builds a 362-byte SMART vendor block holding the given (id, value, rawLow) attributes.</summary>
    private static byte[] Block(params (byte Id, byte Value, ulong Raw)[] attributes)
    {
        var data = new byte[362];
        for (var i = 0; i < attributes.Length; i++)
        {
            var o = 2 + i * 12;
            data[o] = attributes[i].Id;
            data[o + 3] = attributes[i].Value;
            data[o + 4] = attributes[i].Value;
            for (var b = 0; b < 6; b++)
            {
                data[o + 5 + b] = (byte)(attributes[i].Raw >> (8 * b));
            }
        }

        return data;
    }

    [Fact]
    public void Parse_ReadsIdValueAndLittleEndianRaw()
    {
        var parsed = SmartAnalyzer.Parse(Block((9, 95, 0x0102030405), (5, 100, 12)));

        Assert.Equal(2, parsed.Count);
        Assert.Equal(9, parsed[0].Id);
        Assert.Equal(95, parsed[0].Value);
        Assert.Equal(0x0102030405UL, parsed[0].Raw);
        Assert.Equal(12UL, parsed[1].Raw);
    }

    [Fact]
    public void Parse_SkipsEmptySlotsAndToleratesShortBuffers()
    {
        Assert.Empty(SmartAnalyzer.Parse(new byte[362]));
        Assert.Empty(SmartAnalyzer.Parse(new byte[5]));
    }

    [Fact]
    public void Assess_HealthyDriveProducesNoFindings()
    {
        var attrs = SmartAnalyzer.Parse(Block((5, 100, 0), (9, 100, 8000), (197, 100, 0), (198, 100, 0)));
        Assert.Empty(SmartAnalyzer.Assess(attrs, isSsd: false));
    }

    [Theory]
    [InlineData(1, Severity.Warning)]
    [InlineData(49, Severity.Warning)]
    [InlineData(50, Severity.Critical)]
    public void Assess_ReallocatedSectorsEscalate(int count, Severity expected)
    {
        var attrs = SmartAnalyzer.Parse(Block((5, 90, (ulong)count)));
        Assert.Contains(SmartAnalyzer.Assess(attrs, false), f => f.Severity == expected);
    }

    [Fact]
    public void Assess_PendingSectorsAreCritical()
    {
        var attrs = SmartAnalyzer.Parse(Block((197, 100, 3)));
        Assert.Contains(SmartAnalyzer.Assess(attrs, false), f => f.Severity == Severity.Critical);
    }

    [Fact]
    public void Assess_LowSsdLifeIsFlaggedButNotForHdd()
    {
        var attrs = SmartAnalyzer.Parse(Block((231, 8, 0)));
        Assert.Contains(SmartAnalyzer.Assess(attrs, isSsd: true), f => f.Severity == Severity.Critical);
        Assert.Empty(SmartAnalyzer.Assess(attrs, isSsd: false));
    }

    [Fact]
    public void PowerOnHours_IgnoresImplausibleValues()
    {
        Assert.Equal(1234, SmartAnalyzer.PowerOnHours(SmartAnalyzer.Parse(Block((9, 99, 1234)))));
        Assert.Null(SmartAnalyzer.PowerOnHours(SmartAnalyzer.Parse(Block((9, 99, 99_999_999)))));
    }

    [Fact]
    public void HighPowerOnHoursWarnsEarlierForHdd()
    {
        var attrs = SmartAnalyzer.Parse(Block((9, 50, 35_000)));
        Assert.Contains(SmartAnalyzer.Assess(attrs, isSsd: false), f => f.Title.Contains("power-on"));
        Assert.DoesNotContain(SmartAnalyzer.Assess(attrs, isSsd: true), f => f.Title.Contains("power-on"));
    }
}
