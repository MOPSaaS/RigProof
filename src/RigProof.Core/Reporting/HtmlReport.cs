using System.Globalization;
using System.Net;
using System.Text;
using RigProof.Core.Models;

namespace RigProof.Core.Reporting;

/// <summary>Renders a report as one self-contained HTML page (no scripts, no external files, prints well).</summary>
public static class HtmlReport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string VerdictTitle(Verdict v) => v switch
    {
        Verdict.Healthy => "Looks healthy",
        Verdict.Caution => "Caution: things to check",
        _ => "Problems found",
    };

    private static string VerdictBlurb(Report r) => r.Verdict switch
    {
        Verdict.Healthy => "No faults were found in the tests that ran. Read the notes below, then judge the price.",
        Verdict.Caution => $"{r.Count(Severity.Warning)} warning(s) worth checking or using to negotiate. Nothing is a confirmed fault yet.",
        _ => $"{r.Count(Severity.Critical)} serious problem(s) found. Resolve these or walk away before paying.",
    };

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);

    public static string Render(Report r)
    {
        var sb = new StringBuilder(32_000);
        sb.Append("<!DOCTYPE html><html lang=\"en\"><head><meta charset=\"utf-8\">");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">");
        sb.Append($"<title>RigProof report: {E(r.Machine.Manufacturer)} {E(r.Machine.Model)}</title>");
        sb.Append("<style>").Append(Css).Append("</style></head><body><main>");

        // Header
        sb.Append("<header><div><h1>RigProof report</h1>");
        sb.Append($"<p class=\"sub\">{E(r.Machine.Manufacturer)} {E(r.Machine.Model)}</p></div>");
        sb.Append("<dl class=\"meta\">");
        Meta(sb, "Serial", r.Machine.SerialNumber);
        Meta(sb, "OS", r.Machine.OperatingSystem);
        Meta(sb, "Tested", r.StartedAt.ToString("yyyy-MM-dd HH:mm", Inv));
        Meta(sb, "Profile", $"{r.Profile}, {Math.Round(r.Duration.TotalMinutes, 1).ToString(Inv)} min");
        Meta(sb, "Admin rights", r.Machine.IsElevated ? "Yes (full checks)" : "No (some checks limited)");
        sb.Append("</dl></header>");

        // Verdict
        var vClass = r.Verdict.ToString().ToLowerInvariant();
        sb.Append($"<section class=\"verdict {vClass}\"><div class=\"vtitle\">{E(VerdictTitle(r.Verdict))}</div>");
        sb.Append($"<div>{E(VerdictBlurb(r))}</div>");
        sb.Append($"<div class=\"counts\"><span class=\"c crit\">{r.Count(Severity.Critical)} critical</span>");
        sb.Append($"<span class=\"c warn\">{r.Count(Severity.Warning)} warnings</span>");
        sb.Append($"<span class=\"c info\">{r.Count(Severity.Info)} notes</span></div></section>");

        // Overview table
        sb.Append("<h2>Overview</h2><table class=\"overview\"><tbody>");
        foreach (var c in r.Components)
        {
            sb.Append($"<tr><td><span class=\"pill {StatusClass(c.Status)}\">{StatusText(c.Status)}</span></td>");
            sb.Append($"<td class=\"name\"><a href=\"#{E(c.Id)}\">{E(c.Title)}</a></td><td>{E(c.Summary)}</td></tr>");
        }

        sb.Append("</tbody></table>");

        // Top issues
        var issues = r.AllFindings().Where(x => x.Finding.Severity >= Severity.Warning).OrderByDescending(x => x.Finding.Severity).ToList();
        sb.Append("<h2>Issues and quirks</h2>");
        if (issues.Count == 0)
        {
            sb.Append("<p class=\"muted\">Nothing worrying was found.</p>");
        }

        foreach (var (component, finding) in issues)
        {
            FindingBlock(sb, component, finding, showComponent: true);
        }

        // Component details
        sb.Append("<h2>Details</h2>");
        foreach (var c in r.Components)
        {
            sb.Append($"<section class=\"card\" id=\"{E(c.Id)}\"><div class=\"cardhead\"><h3>{E(c.Title)}</h3>");
            sb.Append($"<span class=\"pill {StatusClass(c.Status)}\">{StatusText(c.Status)}</span></div>");
            if (!string.IsNullOrWhiteSpace(c.Summary))
            {
                sb.Append($"<p class=\"summary\">{E(c.Summary)}</p>");
            }

            if (c.Metrics.Count > 0)
            {
                sb.Append("<table class=\"metrics\"><tbody>");
                foreach (var m in c.Metrics)
                {
                    sb.Append($"<tr><th>{E(m.Label)}</th><td>{E(m.Value)}");
                    if (!string.IsNullOrWhiteSpace(m.Note))
                    {
                        sb.Append($"<div class=\"note\">{E(m.Note)}</div>");
                    }

                    sb.Append("</td></tr>");
                }

                sb.Append("</tbody></table>");
            }

            foreach (var s in c.Series)
            {
                Sparkline(sb, s);
            }

            foreach (var f in c.Findings.OrderByDescending(f => f.Severity))
            {
                FindingBlock(sb, c, f, showComponent: false);
            }

            sb.Append("</section>");
        }

        sb.Append("<footer><p>This is a quick snapshot, not a guarantee. It cannot see problems that only appear after hours of use, ");
        sb.Append("faults in parts it does not test (keyboard, ports, hinges, screen condition), or SMART data a seller has reset. ");
        sb.Append("Inspect the machine physically as well.</p>");
        sb.Append($"<p class=\"brand\">Generated by <a href=\"{Branding.SourceUrl}\">RigProof {E(r.ToolVersion)}</a>. ");
        sb.Append($"Made by <a href=\"{Branding.PublisherUrl}\">{Branding.Publisher}</a>.</p></footer>");
        sb.Append("</main></body></html>");
        return sb.ToString();
    }

    private static void Meta(StringBuilder sb, string label, string value)
        => sb.Append($"<div><dt>{E(label)}</dt><dd>{E(value)}</dd></div>");

    private static void FindingBlock(StringBuilder sb, ComponentResult c, Finding f, bool showComponent)
    {
        var cls = f.Severity.ToString().ToLowerInvariant();
        sb.Append($"<div class=\"finding {cls}\"><div class=\"ftitle\"><span class=\"tag {cls}\">{f.Severity}</span> {E(f.Title)}");
        if (showComponent)
        {
            sb.Append($" <span class=\"where\">{E(c.Title)}</span>");
        }

        sb.Append("</div>");
        sb.Append($"<div class=\"fdetail\">{E(f.Detail)}</div>");
        if (!string.IsNullOrWhiteSpace(f.Advice))
        {
            sb.Append($"<div class=\"fadvice\"><b>What to do:</b> {E(f.Advice)}</div>");
        }

        sb.Append("</div>");
    }

    private static void Sparkline(StringBuilder sb, DataSeries s)
    {
        if (s.Values.Length < 2)
        {
            return;
        }

        const double w = 640, h = 80, pad = 6;
        var min = s.Values.Min();
        var max = s.Values.Max();
        var span = Math.Max(1e-9, max - min);
        var pts = new StringBuilder();
        for (var i = 0; i < s.Values.Length; i++)
        {
            var x = pad + (w - 2 * pad) * i / (s.Values.Length - 1);
            var y = h - pad - (h - 2 * pad) * (s.Values[i] - min) / span;
            pts.Append(x.ToString("0.#", Inv)).Append(',').Append(y.ToString("0.#", Inv)).Append(' ');
        }

        sb.Append("<figure class=\"spark\">");
        sb.Append($"<figcaption>{E(s.Name)} <span class=\"muted\">(min {min.ToString("0.#", Inv)}, avg {s.Values.Average().ToString("0.#", Inv)}, max {max.ToString("0.#", Inv)} {E(s.Unit)})</span></figcaption>");
        sb.Append($"<svg viewBox=\"0 0 {w} {h}\" preserveAspectRatio=\"none\" role=\"img\" aria-label=\"{E(s.Name)}\">");
        sb.Append($"<polyline fill=\"none\" stroke=\"#2563eb\" stroke-width=\"2\" points=\"{pts}\"/></svg></figure>");
    }

    private static string StatusClass(ComponentStatus s) => s switch
    {
        ComponentStatus.Pass => "pass",
        ComponentStatus.Warning => "warn",
        ComponentStatus.Fail => "fail",
        ComponentStatus.Error => "err",
        _ => "na",
    };

    private static string StatusText(ComponentStatus s) => s switch
    {
        ComponentStatus.Pass => "PASS",
        ComponentStatus.Warning => "CHECK",
        ComponentStatus.Fail => "FAIL",
        ComponentStatus.NotPresent => "NOT PRESENT",
        ComponentStatus.Skipped => "SKIPPED",
        ComponentStatus.Error => "TEST ERROR",
        ComponentStatus.Running => "RUNNING",
        _ => "PENDING",
    };

    private const string Css = @"
:root{--ink:#111827;--muted:#6b7280;--line:#e5e7eb;--bg:#f3f4f6;--card:#fff;--ok:#15803d;--warn:#b45309;--bad:#b91c1c;--blue:#2563eb}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--ink);font:15px/1.5 -apple-system,Segoe UI,Roboto,Helvetica,Arial,sans-serif}
main{max-width:920px;margin:0 auto;padding:24px 16px 48px}
header{display:flex;flex-wrap:wrap;gap:16px;justify-content:space-between;align-items:flex-end;margin-bottom:16px}
h1{margin:0;font-size:26px}h2{margin:28px 0 10px;font-size:18px}h3{margin:0;font-size:16px}
.sub{margin:2px 0 0;color:var(--muted);font-size:17px}
.meta{display:grid;grid-template-columns:repeat(auto-fit,minmax(150px,1fr));gap:8px 18px;margin:0;font-size:13px}
.meta dt{color:var(--muted)}.meta dd{margin:0;font-weight:600;word-break:break-word}
.verdict{border-radius:12px;padding:18px 20px;color:#fff;margin:8px 0}
.verdict.healthy{background:var(--ok)}.verdict.caution{background:var(--warn)}.verdict.problems{background:var(--bad)}
.vtitle{font-size:24px;font-weight:700;margin-bottom:2px}
.counts{margin-top:10px;display:flex;gap:8px;flex-wrap:wrap}.c{background:rgba(255,255,255,.2);padding:2px 10px;border-radius:99px;font-size:13px;font-weight:600}
table{border-collapse:collapse;width:100%}
.overview td{padding:7px 8px;border-bottom:1px solid var(--line);background:var(--card);vertical-align:top}
.overview .name{font-weight:600;white-space:nowrap}.overview a{color:inherit;text-decoration:none}
.pill{display:inline-block;min-width:78px;text-align:center;padding:1px 8px;border-radius:99px;font-size:11px;font-weight:700;letter-spacing:.04em;color:#fff}
.pill.pass{background:var(--ok)}.pill.warn{background:var(--warn)}.pill.fail{background:var(--bad)}.pill.na{background:#9ca3af}.pill.err{background:#7c3aed}
.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:14px 16px;margin:12px 0;break-inside:avoid}
.cardhead{display:flex;justify-content:space-between;align-items:center;gap:10px}
.summary{margin:6px 0 10px;color:var(--muted)}
.metrics th{width:34%;text-align:left;font-weight:500;color:var(--muted);padding:5px 10px 5px 0;vertical-align:top;border-top:1px solid var(--line)}
.metrics td{padding:5px 0;border-top:1px solid var(--line);word-break:break-word}.note{color:var(--muted);font-size:12px}
.finding{border-left:4px solid var(--muted);background:var(--card);border-radius:6px;padding:8px 12px;margin:8px 0;border-top:1px solid var(--line);border-right:1px solid var(--line);border-bottom:1px solid var(--line)}
.finding.critical{border-left-color:var(--bad)}.finding.warning{border-left-color:var(--warn)}.finding.info{border-left-color:var(--blue)}
.ftitle{font-weight:600}.where{color:var(--muted);font-weight:400;font-size:12px;margin-left:6px}
.tag{font-size:10px;letter-spacing:.05em;text-transform:uppercase;padding:1px 6px;border-radius:4px;color:#fff;margin-right:4px;vertical-align:1px}
.tag.critical{background:var(--bad)}.tag.warning{background:var(--warn)}.tag.info{background:var(--blue)}
.fdetail{margin-top:2px}.fadvice{margin-top:4px;color:#374151;font-size:14px}.muted{color:var(--muted)}
.spark{margin:10px 0 4px}.spark figcaption{font-size:12px;margin-bottom:2px}.spark svg{width:100%;height:80px;background:#f9fafb;border:1px solid var(--line);border-radius:6px}
footer{margin-top:30px;color:var(--muted);font-size:12px}.brand{text-align:right}footer a{color:var(--blue);text-decoration:none}
@media print{body{background:#fff}.card,.finding{break-inside:avoid}}
";
}
