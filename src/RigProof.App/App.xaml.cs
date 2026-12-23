using System.Windows;

namespace RigProof.App;

public partial class App : Application
{
    public App()
    {
        // Last line of defence: show a message instead of a silent crash on a machine we know nothing about.
        DispatcherUnhandledException += (_, e) =>
        {
            MessageBox.Show($"RigProof hit an unexpected problem:\n\n{e.Exception.Message}", "RigProof", MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
        };
    }
}
