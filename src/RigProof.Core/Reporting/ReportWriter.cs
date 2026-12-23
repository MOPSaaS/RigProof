using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RigProof.Core.Models;

namespace RigProof.Core.Reporting;

/// <summary>Writes a finished <see cref="Report"/> to disk as a shareable HTML page plus machine-readable JSON.</summary>
public static class ReportWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Writes HTML and JSON into <paramref name="directory"/> and returns the file paths (HTML first).</summary>
    public static IReadOnlyList<string> WriteAll(Report report, string directory)
    {
        Directory.CreateDirectory(directory);
        var baseName = BuildFileName(report);
        var htmlPath = Path.Combine(directory, baseName + ".html");
        var jsonPath = Path.Combine(directory, baseName + ".json");
        File.WriteAllText(htmlPath, HtmlReport.Render(report), new UTF8Encoding(false));
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(report, JsonOptions), new UTF8Encoding(false));
        return new[] { htmlPath, jsonPath };
    }

    public static string BuildFileName(Report report)
    {
        var raw = $"RigProof_{report.Machine.Manufacturer}_{report.Machine.Model}_{report.Machine.SerialNumber}_{report.StartedAt:yyyyMMdd-HHmm}";
        return Regex.Replace(raw, @"[^A-Za-z0-9_\-]+", "-").Trim('-');
    }

    /// <summary>A plain-text summary suitable for pasting into a chat or listing message.</summary>
    public static string ToPlainText(Report report)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"RigProof: {report.Machine.Manufacturer} {report.Machine.Model} (serial {report.Machine.SerialNumber})");
        sb.AppendLine($"Verdict: {HtmlReport.VerdictTitle(report.Verdict)}. Critical {report.Count(Severity.Critical)}, warnings {report.Count(Severity.Warning)}.");
        sb.AppendLine();
        foreach (var c in report.Components)
        {
            sb.AppendLine($"{c.Title}: {c.Status}. {c.Summary}");
        }

        var issues = report.AllFindings().Where(x => x.Finding.Severity >= Severity.Warning).OrderByDescending(x => x.Finding.Severity).ToList();
        if (issues.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("Issues:");
            foreach (var (component, finding) in issues)
            {
                sb.AppendLine($"- [{finding.Severity}] {component.Title}: {finding.Title}");
            }
        }

        return sb.ToString();
    }
}
