using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace RigProof.App.Tools;

/// <summary>
/// Full-screen colour cycle for spotting dead or stuck pixels, backlight bleed, yellow tint and flicker.
/// Click or press Space for the next colour, Esc to leave.
/// </summary>
public sealed class ScreenTestWindow : Window
{
    private static readonly (string Name, Brush Fill)[] Stages =
    {
        ("Black: look for bright dots and light leaking at the edges", Brushes.Black),
        ("White: look for dark dots, stains and yellow or pink tint", Brushes.White),
        ("Red", Brushes.Red),
        ("Green", Brushes.Lime),
        ("Blue", Brushes.Blue),
        ("Grey: look for uneven brightness and vertical banding", new SolidColorBrush(Color.FromRgb(128, 128, 128))),
        ("Gradient: look for visible steps or banding", new LinearGradientBrush(Colors.Black, Colors.White, 0)),
    };

    private readonly Border _background = new();
    private readonly TextBlock _hint = new()
    {
        Foreground = Brushes.Gray,
        FontSize = 20,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Bottom,
        Margin = new Thickness(0, 0, 0, 40),
        TextAlignment = TextAlignment.Center,
        Background = new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)),
        Padding = new Thickness(14, 8, 14, 8),
    };

    private readonly DispatcherTimer _hintTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private int _stage;

    public ScreenTestWindow()
    {
        WindowStyle = WindowStyle.None;
        WindowState = WindowState.Maximized;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        Title = "Screen test";

        var grid = new Grid();
        grid.Children.Add(_background);
        grid.Children.Add(_hint);
        Content = grid;

        _hintTimer.Tick += (_, _) =>
        {
            _hintTimer.Stop();
            _hint.Visibility = Visibility.Collapsed;
        };

        MouseLeftButtonDown += (_, _) => Advance(1);
        MouseRightButtonDown += (_, _) => Advance(-1);
        KeyDown += OnKeyDown;
        Loaded += (_, _) => Show(0);
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                Close();
                break;
            case Key.Space or Key.Right or Key.Enter or Key.Down:
                Advance(1);
                break;
            case Key.Left or Key.Up or Key.Back:
                Advance(-1);
                break;
        }
    }

    private void Advance(int step) => Show((_stage + step + Stages.Length) % Stages.Length);

    private void Show(int stage)
    {
        _stage = stage;
        _background.Background = Stages[stage].Fill;
        _hint.Text = $"{Stages[stage].Name}\nClick or Space: next colour.  Right click: back.  Esc: exit.   ({stage + 1}/{Stages.Length})";
        _hint.Visibility = Visibility.Visible;
        _hintTimer.Stop();
        _hintTimer.Start();
    }
}
