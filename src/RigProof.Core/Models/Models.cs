namespace RigProof.Core.Models;

/// <summary>How serious a finding is. Ordered so that a higher value is worse.</summary>
public enum Severity
{
    Info = 0,
    Warning = 1,
    Critical = 2,
}

/// <summary>Outcome of one component test.</summary>
public enum ComponentStatus
{
    /// <summary>Test has not run yet.</summary>
    Pending,
    Running,
    Pass,
    Warning,
    Fail,
    /// <summary>The hardware does not exist on this machine (for example no Bluetooth).</summary>
    NotPresent,
    /// <summary>Present but could not be tested (no permission, no cable, switched off).</summary>
    Skipped,
    /// <summary>The test itself crashed. This is a bug in the tester, not a verdict on the hardware.</summary>
    Error,
}

/// <summary>Test depth. Controls how long stress and benchmark phases run.</summary>
public enum TestProfile
{
    Quick,
    Standard,
    Thorough,
}

/// <summary>One thing worth telling the buyer about.</summary>
public sealed record Finding(Severity Severity, string Title, string Detail, string? Advice = null);

/// <summary>A labelled measurement or fact shown in the report.</summary>
public sealed record Metric(string Label, string Value, string? Note = null);

/// <summary>A value sampled once per interval, drawn as a small chart in the report.</summary>
public sealed record DataSeries(string Name, string Unit, double[] Values, double IntervalSeconds = 1.0);

/// <summary>Everything one test learned about one component.</summary>
public sealed class ComponentResult
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public ComponentStatus Status { get; set; } = ComponentStatus.Pending;
    public string Summary { get; set; } = string.Empty;
    public List<Metric> Metrics { get; } = new();
    public List<Finding> Findings { get; } = new();
    public List<DataSeries> Series { get; } = new();
    public TimeSpan Duration { get; set; }

    public Metric AddMetric(string label, string value, string? note = null)
    {
        var m = new Metric(label, value, note);
        Metrics.Add(m);
        return m;
    }

    public void AddFinding(Severity severity, string title, string detail, string? advice = null)
        => Findings.Add(new Finding(severity, title, detail, advice));

    public Severity? WorstSeverity => Findings.Count == 0 ? null : Findings.Max(f => f.Severity);

    /// <summary>
    /// Derives <see cref="Status"/> from the findings. Leaves NotPresent, Skipped and Error alone.
    /// </summary>
    public void Conclude()
    {
        if (Status is ComponentStatus.NotPresent or ComponentStatus.Skipped or ComponentStatus.Error)
        {
            return;
        }

        Status = WorstSeverity switch
        {
            Severity.Critical => ComponentStatus.Fail,
            Severity.Warning => ComponentStatus.Warning,
            _ => ComponentStatus.Pass,
        };
    }
}

public enum Verdict
{
    Healthy,
    Caution,
    Problems,
}

/// <summary>Identity of the machine under test, shown at the top of the report.</summary>
public sealed class MachineIdentity
{
    public string Manufacturer { get; set; } = "Unknown";
    public string Model { get; set; } = "Unknown";
    public string SerialNumber { get; set; } = "Unknown";
    public string OperatingSystem { get; set; } = "Unknown";
    public bool IsLaptop { get; set; }
    public bool IsElevated { get; set; }
}

/// <summary>The full output of one run.</summary>
public sealed class Report
{
    public string ToolVersion { get; set; } = "1.0.0";
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.Now;
    public TimeSpan Duration { get; set; }
    public TestProfile Profile { get; set; }
    public MachineIdentity Machine { get; set; } = new();
    public List<ComponentResult> Components { get; set; } = new();

    public IEnumerable<(ComponentResult Component, Finding Finding)> AllFindings()
        => Components.SelectMany(c => c.Findings.Select(f => (c, f)));

    public Verdict Verdict
    {
        get
        {
            var worst = AllFindings().Select(x => (Severity?)x.Finding.Severity).Max();
            if (Components.Any(c => c.Status == ComponentStatus.Fail) || worst == Severity.Critical)
            {
                return Verdict.Problems;
            }

            return worst == Severity.Warning ? Verdict.Caution : Verdict.Healthy;
        }
    }

    public int Count(Severity severity) => AllFindings().Count(x => x.Finding.Severity == severity);
}
