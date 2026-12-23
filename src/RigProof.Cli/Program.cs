using RigProof.Core.Models;
using RigProof.Core.Reporting;
using RigProof.Core.Runner;

// Headless runner: rigproof-cli [--profile quick|standard|thorough] [--out <folder>] [--no-internet] [--only id,id]
var profile = TestProfile.Standard;
var outDir = Path.Combine(AppContext.BaseDirectory, "reports");
var internet = true;
HashSet<string>? only = null;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--profile" when i + 1 < args.Length:
            profile = Enum.Parse<TestProfile>(args[++i], ignoreCase: true);
            break;
        case "--out" when i + 1 < args.Length:
            outDir = args[++i];
            break;
        case "--no-internet":
            internet = false;
            break;
        case "--only" when i + 1 < args.Length:
            only = args[++i].Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            break;
        default:
            Console.Error.WriteLine($"Unknown argument: {args[i]}");
            return 2;
    }
}

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

var tests = TestRunner.CreateDefault().Tests.Where(t => only is null || only.Contains(t.Id)).ToList();
var runner = new TestRunner(tests);
var lastLine = string.Empty;
var events = new RunnerEvents
{
    ComponentStarted = c => Console.WriteLine($"> {c.Title}"),
    ComponentFinished = c => Console.WriteLine($"  [{c.Status}] {c.Summary} ({c.Duration.TotalSeconds:0.0}s)"),
    Progress = (f, s) =>
    {
        if (s != lastLine)
        {
            lastLine = s;
            Console.WriteLine($"    {f * 100:0}% {s}");
        }
    },
};

Console.WriteLine($"RigProof CLI, profile {profile}, admin: {RigProof.Core.Infrastructure.Privileges.IsElevated()}");
var report = await runner.RunAsync(profile, internet, events, cts.Token);

Console.WriteLine();
Console.WriteLine($"VERDICT: {report.Verdict}  (critical {report.Count(Severity.Critical)}, warnings {report.Count(Severity.Warning)}, info {report.Count(Severity.Info)})");
foreach (var (component, finding) in report.AllFindings().OrderByDescending(x => x.Finding.Severity))
{
    Console.WriteLine($"  [{finding.Severity}] {component.Title}: {finding.Title}");
    Console.WriteLine($"      {finding.Detail}");
}

Directory.CreateDirectory(outDir);
var files = ReportWriter.WriteAll(report, outDir);
Console.WriteLine();
foreach (var f in files)
{
    Console.WriteLine($"Wrote {f}");
}

return 0;
