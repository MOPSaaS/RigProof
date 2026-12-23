using System.IO;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RigProof.App.Tools;
using RigProof.Core.Infrastructure;
using RigProof.Core.Models;
using RigProof.Core.Reporting;
using RigProof.Core.Runner;

namespace RigProof.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject
{
    private readonly TestRunner _runner = TestRunner.CreateDefault();
    private readonly OverviewViewModel _overview = new();
    private readonly List<ComponentViewModel> _components;
    private CancellationTokenSource? _cts;
    private Report? _report;

    public MainViewModel()
    {
        _components = _runner.Tests.Select(t => new ComponentViewModel(t.Id, t.Title)).ToList();
        Entries.Add(_overview);
        foreach (var c in _components)
        {
            Entries.Add(c);
        }

        _overview.OpenReportCommand = new RelayCommand(OpenReport, () => _overview.ReportPath.Length > 0);
        _overview.OpenFolderCommand = new RelayCommand(OpenFolder);
        _overview.CopySummaryCommand = new RelayCommand(CopySummary, () => _report is not null);
        _overview.PropertyChanged += OnOverviewChanged;

        IsElevated = Privileges.IsElevated();
        SelectedEntry = _overview;
        UpdateHint();
    }

    public ObservableCollection<EntryViewModel> Entries { get; } = new();

    /// <summary>Raised when a test starts, so the list can scroll it into view.</summary>
    public event Action<EntryViewModel>? EntryActivated;

    public bool IsElevated { get; }

    public bool ShowAdminBanner => !IsElevated;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    private bool _isRunning;

    public bool IsIdle => !IsRunning;

    [ObservableProperty]
    private EntryViewModel? _selectedEntry;

    [ObservableProperty]
    private double _progress;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private bool _allowInternet = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsQuick), nameof(IsStandard), nameof(IsThorough), nameof(DurationHint))]
    private TestProfile _profile = TestProfile.Standard;

    public bool IsQuick { get => Profile == TestProfile.Quick; set { if (value) Profile = TestProfile.Quick; } }

    public bool IsStandard { get => Profile == TestProfile.Standard; set { if (value) Profile = TestProfile.Standard; } }

    public bool IsThorough { get => Profile == TestProfile.Thorough; set { if (value) Profile = TestProfile.Thorough; } }

    public string DurationHint => Profile switch
    {
        TestProfile.Quick => "About 2 minutes. A fast look, good for ruling out obvious problems.",
        TestProfile.Thorough => "About 12 minutes. Heats the machine fully, best for a serious purchase.",
        _ => "About 5 minutes (longer with several drives). Recommended for most checks.",
    };

    private void UpdateHint() => _overview.DurationHint = DurationHint;

    partial void OnProfileChanged(TestProfile value) => UpdateHint();

    private void OnOverviewChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(OverviewViewModel.ReportPath) or nameof(OverviewViewModel.HasReport))
        {
            _overview.OpenReportCommand?.NotifyCanExecuteChanged();
            _overview.CopySummaryCommand?.NotifyCanExecuteChanged();
        }
    }

    // ---------------------------------------------------------------- run

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private async Task StartAsync()
    {
        IsRunning = true;
        _overview.IsRunning = true;
        _overview.LiveStatus = "Starting";
        StartCommand.NotifyCanExecuteChanged();
        Progress = 0;
        StatusText = "Starting";
        _report = null;
        _overview.Clear();
        foreach (var c in _components)
        {
            c.Reset();
        }

        SelectedEntry = _overview;
        _cts = new CancellationTokenSource();

        var events = new RunnerEvents
        {
            ComponentStarted = r => Post(() =>
            {
                var vm = _components.First(c => c.Id == r.Id);
                vm.Begin();
                EntryActivated?.Invoke(vm);
            }),
            ComponentFinished = r => Post(() =>
            {
                var vm = _components.First(c => c.Id == r.Id);
                vm.Apply(r);
            }),
            Progress = (fraction, text) => Post(() =>
            {
                Progress = fraction;
                StatusText = text;
                _overview.LiveStatus = text;
            }),
        };

        try
        {
            _report = await _runner.RunAsync(Profile, AllowInternet, events, _cts.Token);
            var path = SaveReport(_report);
            _overview.Show(_report, path);
            StatusText = "Done";
            Progress = 1;
            SelectedEntry = _overview;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Cancelled";
            _overview.Summary = "Cancelled";
            foreach (var c in _components.Where(c => c.Status is ComponentStatus.Running))
            {
                c.Status = ComponentStatus.Skipped;
                c.Summary = "Cancelled";
            }
        }
        catch (Exception ex)
        {
            StatusText = "The test run failed";
            MessageBox.Show($"The test run failed unexpectedly:\n\n{ex.Message}", "RigProof", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsRunning = false;
            _overview.IsRunning = false;
            StartCommand.NotifyCanExecuteChanged();
            _cts.Dispose();
            _cts = null;
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        StatusText = "Stopping";
        _cts?.Cancel();
    }

    private static void Post(Action action) => Application.Current.Dispatcher.BeginInvoke(action);

    // ---------------------------------------------------------------- reports

    private static string ReportFolder()
    {
        var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
        var preferred = Path.Combine(exeDir, "Reports");
        try
        {
            Directory.CreateDirectory(preferred);
            var probe = Path.Combine(preferred, ".write-test");
            File.WriteAllText(probe, "x");
            File.Delete(probe);
            return preferred;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The app is on read-only media or in a protected folder: fall back to Documents.
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "RigProof Reports");
        }
    }

    private static string SaveReport(Report report) => ReportWriter.WriteAll(report, ReportFolder())[0];

    private void OpenReport()
    {
        if (_overview.ReportPath.Length > 0)
        {
            Process.Start(new ProcessStartInfo(_overview.ReportPath) { UseShellExecute = true });
        }
    }

    private void OpenFolder()
    {
        var folder = _overview.ReportPath.Length > 0 ? Path.GetDirectoryName(_overview.ReportPath)! : ReportFolder();
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void CopySummary()
    {
        if (_report is not null)
        {
            Clipboard.SetText(ReportWriter.ToPlainText(_report));
            StatusText = "Summary copied to the clipboard";
        }
    }

    // ---------------------------------------------------------------- tools and elevation

    [RelayCommand]
    private void RelaunchAsAdmin()
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (Win32Exception)
        {
            // The user declined the UAC prompt. Stay as we are.
            StatusText = "Administrator restart was cancelled";
        }
    }

    [RelayCommand]
    private void ScreenTest() => new ScreenTestWindow { Owner = Application.Current.MainWindow }.Show();

    [RelayCommand]
    private void KeyboardTest() => new KeyboardTestWindow { Owner = Application.Current.MainWindow }.Show();

    [RelayCommand]
    private void SpeakerTest() => new SpeakerTestWindow { Owner = Application.Current.MainWindow }.ShowDialog();

    public void CancelIfRunning() => _cts?.Cancel();
}
