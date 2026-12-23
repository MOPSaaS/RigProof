using System.Diagnostics;
using System.Windows;
using System.Windows.Navigation;
using RigProof.App.ViewModels;
using RigProof.Core.Models;

namespace RigProof.App;

/// <summary>
/// Command line: <c>RigProof.exe --start [--profile quick|standard|thorough] [--no-internet]</c> begins a run as soon as
/// the window opens, for scripted or kiosk-style use.
/// </summary>
public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Closing += (_, _) => _viewModel.CancelIfRunning();
        Loaded += OnLoaded;
        _viewModel.EntryActivated += entry => EntryList.ScrollIntoView(entry);
    }

    private void OnLinkRequested(object sender, RequestNavigateEventArgs e)
    {
        e.Handled = true;
        try
        {
            // Going through Explorer keeps the browser unelevated when RigProof runs as administrator.
            Process.Start("explorer.exe", e.Uri.AbsoluteUri)?.Dispose();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            MessageBox.Show(this, $"Could not open the browser ({ex.Message}).\n\n{e.Uri.AbsoluteUri}", "RigProof");
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        var args = Environment.GetCommandLineArgs().Skip(1).ToList();
        var profileIndex = args.FindIndex(a => a.Equals("--profile", StringComparison.OrdinalIgnoreCase));
        if (profileIndex >= 0 && profileIndex + 1 < args.Count && Enum.TryParse<TestProfile>(args[profileIndex + 1], true, out var profile))
        {
            _viewModel.Profile = profile;
        }

        if (args.Contains("--no-internet", StringComparer.OrdinalIgnoreCase))
        {
            _viewModel.AllowInternet = false;
        }

        if (args.Contains("--start", StringComparer.OrdinalIgnoreCase))
        {
            _viewModel.StartCommand.Execute(null);
        }
    }
}
