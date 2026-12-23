using RigProof.Core.Models;
using RigProof.Core.Reporting;

namespace RigProof.Core.Tests.Unit;

public class ReportTests
{
    private static Report With(params (ComponentStatus Status, Severity? Severity)[] parts)
    {
        var report = new Report { Machine = { Manufacturer = "Acme", Model = "X1", SerialNumber = "S/N 1" } };
        var i = 0;
        foreach (var (status, severity) in parts)
        {
            var c = new ComponentResult { Id = $"c{i}", Title = $"Component {i++}", Status = status };
            if (severity is { } s)
            {
                c.AddFinding(s, "Something", "Detail", "Advice");
            }

            c.Conclude();
            report.Components.Add(c);
        }

        return report;
    }

    [Fact]
    public void Conclude_MapsWorstSeverityToStatus()
    {
        Assert.Equal(ComponentStatus.Pass, With((ComponentStatus.Running, null)).Components[0].Status);
        Assert.Equal(ComponentStatus.Pass, With((ComponentStatus.Running, Severity.Info)).Components[0].Status);
        Assert.Equal(ComponentStatus.Warning, With((ComponentStatus.Running, Severity.Warning)).Components[0].Status);
        Assert.Equal(ComponentStatus.Fail, With((ComponentStatus.Running, Severity.Critical)).Components[0].Status);
    }

    [Fact]
    public void Conclude_LeavesNotPresentSkippedAndErrorAlone()
    {
        foreach (var status in new[] { ComponentStatus.NotPresent, ComponentStatus.Skipped, ComponentStatus.Error })
        {
            Assert.Equal(status, With((status, Severity.Critical)).Components[0].Status);
        }
    }

    [Fact]
    public void Verdict_FollowsTheWorstFinding()
    {
        Assert.Equal(Verdict.Healthy, With((ComponentStatus.Running, null), (ComponentStatus.Running, Severity.Info)).Verdict);
        Assert.Equal(Verdict.Caution, With((ComponentStatus.Running, Severity.Warning), (ComponentStatus.Running, null)).Verdict);
        Assert.Equal(Verdict.Problems, With((ComponentStatus.Running, Severity.Warning), (ComponentStatus.Running, Severity.Critical)).Verdict);
    }

    [Fact]
    public void Verdict_IsHealthyWhenEmpty()
    {
        Assert.Equal(Verdict.Healthy, new Report().Verdict);
    }

    [Fact]
    public void Html_EncodesUntrustedTextAndContainsNoScript()
    {
        var report = With((ComponentStatus.Running, Severity.Warning));
        report.Machine.Model = "<script>alert(1)</script>";
        report.Components[0].AddMetric("<b>Label</b>", "a & b");

        var html = HtmlReport.Render(report);

        Assert.DoesNotContain("<script", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("a &amp; b", html);
        Assert.Contains("Caution", html);
    }

    [Fact]
    public void Html_CreditsThePublisher()
    {
        var html = HtmlReport.Render(With((ComponentStatus.Running, null)));

        Assert.Contains($"href=\"{Branding.PublisherUrl}\">{Branding.Publisher}</a>", html);
        Assert.Contains($"href=\"{Branding.SourceUrl}\"", html);
    }

    [Fact]
    public void Html_RendersSparklineForSeries()
    {
        var report = With((ComponentStatus.Running, null));
        report.Components[0].Series.Add(new DataSeries("Load", "%", new[] { 1.0, 5.0, 3.0 }));
        Assert.Contains("<polyline", HtmlReport.Render(report));
    }

    [Fact]
    public void FileName_IsSafeForTheFileSystem()
    {
        var report = With((ComponentStatus.Running, null));
        report.Machine.Model = "Model: A/B*?";
        var name = ReportWriter.BuildFileName(report);
        Assert.Equal(-1, name.IndexOfAny(Path.GetInvalidFileNameChars()));
    }

    [Fact]
    public void PlainText_ListsIssues()
    {
        var text = ReportWriter.ToPlainText(With((ComponentStatus.Running, Severity.Critical)));
        Assert.Contains("Problems found", text);
        Assert.Contains("[Critical]", text);
    }

    [Fact]
    public void WriteAll_WritesHtmlAndJson()
    {
        var dir = Path.Combine(Path.GetTempPath(), "rigproof-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            var files = ReportWriter.WriteAll(With((ComponentStatus.Running, Severity.Warning)), dir);
            Assert.Equal(2, files.Count);
            Assert.All(files, f => Assert.True(File.Exists(f)));
            Assert.Contains("\"Verdict\": \"Caution\"", File.ReadAllText(files[1]));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
