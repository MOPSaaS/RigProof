using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RigProof.Core.Models;
using RigProof.Core.Reporting;

namespace RigProof.App.ViewModels;

/// <summary>One row in the left-hand list: either the overall summary or a component.</summary>
public abstract partial class EntryViewModel : ObservableObject
{
    protected EntryViewModel(string title) => Title = title;

    public string Title { get; }

    [ObservableProperty]
    private ComponentStatus _status = ComponentStatus.Pending;

    [ObservableProperty]
    private string _summary = string.Empty;
}

public sealed record SeriesView(string Caption, double[] Values);

public sealed record IssueView(Finding Finding, string Where);

public sealed partial class ComponentViewModel : EntryViewModel
{
    public ComponentViewModel(string id, string title)
        : base(title)
    {
        Id = id;
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Status))
            {
                OnPropertyChanged(nameof(IsRunning));
            }
        };
    }

    public string Id { get; }

    public ObservableCollection<Metric> Metrics { get; } = new();

    public ObservableCollection<Finding> Findings { get; } = new();

    public ObservableCollection<SeriesView> Series { get; } = new();

    public bool IsRunning => Status == ComponentStatus.Running;

    public void Reset()
    {
        Status = ComponentStatus.Pending;
        Summary = string.Empty;
        Metrics.Clear();
        Findings.Clear();
        Series.Clear();
    }

    public void Begin()
    {
        Reset();
        Status = ComponentStatus.Running;
        Summary = "Testing now";
    }

    public void Apply(ComponentResult result)
    {
        Metrics.Clear();
        Findings.Clear();
        Series.Clear();
        foreach (var m in result.Metrics)
        {
            Metrics.Add(m);
        }

        foreach (var f in result.Findings.OrderByDescending(f => f.Severity))
        {
            Findings.Add(f);
        }

        foreach (var s in result.Series)
        {
            var unit = string.IsNullOrEmpty(s.Unit) ? string.Empty : " " + s.Unit;
            Series.Add(new SeriesView(
                $"{s.Name}: min {s.Values.Min():0.#}, avg {s.Values.Average():0.#}, max {s.Values.Max():0.#}{unit}",
                s.Values));
        }

        Summary = result.Summary;
        Status = result.Status;
    }
}

public sealed partial class OverviewViewModel : EntryViewModel
{
    public OverviewViewModel()
        : base("Overall result")
    {
        Summary = "Press START TEST";
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWelcome))]
    private bool _hasReport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowWelcome))]
    private bool _isRunning;

    [ObservableProperty]
    private string _liveStatus = string.Empty;

    public bool ShowWelcome => !HasReport && !IsRunning;

    public string CriticalText => $"{CriticalCount} critical";

    public string WarningText => $"{WarningCount} warning{(WarningCount == 1 ? string.Empty : "s")}";

    public string NoteText => $"{NoteCount} note{(NoteCount == 1 ? string.Empty : "s")}";

    [ObservableProperty]
    private Verdict _verdict;

    [ObservableProperty]
    private string _verdictTitle = string.Empty;

    [ObservableProperty]
    private string _verdictBlurb = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CriticalText))]
    private int _criticalCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WarningText))]
    private int _warningCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NoteText))]
    private int _noteCount;

    [ObservableProperty]
    private string _machineLine = string.Empty;

    [ObservableProperty]
    private string _reportPath = string.Empty;

    [ObservableProperty]
    private string _durationHint = string.Empty;

    public ObservableCollection<IssueView> Issues { get; } = new();

    public IRelayCommand? OpenReportCommand { get; set; }

    public IRelayCommand? OpenFolderCommand { get; set; }

    public IRelayCommand? CopySummaryCommand { get; set; }

    public void Clear()
    {
        HasReport = false;
        Issues.Clear();
        Status = ComponentStatus.Pending;
        Summary = "Running...";
    }

    public void Show(Report report, string reportPath)
    {
        Verdict = report.Verdict;
        VerdictTitle = HtmlReport.VerdictTitle(report.Verdict);
        CriticalCount = report.Count(Severity.Critical);
        WarningCount = report.Count(Severity.Warning);
        NoteCount = report.Count(Severity.Info);
        VerdictBlurb = report.Verdict switch
        {
            Verdict.Healthy => "No faults were found in the tests that ran. Read the notes, then judge the price.",
            Verdict.Caution => $"{WarningCount} warning(s) worth checking or using to negotiate. Nothing is a confirmed fault yet.",
            _ => $"{CriticalCount} serious problem(s) found. Resolve these or walk away before paying.",
        };
        MachineLine = $"{report.Machine.Manufacturer} {report.Machine.Model}, serial {report.Machine.SerialNumber}";
        ReportPath = reportPath;

        Issues.Clear();
        foreach (var (component, finding) in report.AllFindings()
                     .Where(x => x.Finding.Severity >= Severity.Warning)
                     .OrderByDescending(x => x.Finding.Severity))
        {
            Issues.Add(new IssueView(finding, component.Title));
        }

        Status = report.Verdict switch
        {
            Verdict.Healthy => ComponentStatus.Pass,
            Verdict.Caution => ComponentStatus.Warning,
            _ => ComponentStatus.Fail,
        };
        Summary = report.Verdict switch
        {
            Verdict.Healthy => "Looks healthy",
            Verdict.Caution => $"{WarningCount} thing(s) to check",
            _ => $"{CriticalCount} serious problem(s)",
        };
        HasReport = true;
    }
}
