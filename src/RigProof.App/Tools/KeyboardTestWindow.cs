using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace RigProof.App.Tools;

/// <summary>On-screen keyboard that lights each key as it is pressed, so dead keys stand out.</summary>
public sealed class KeyboardTestWindow : Window
{
    private const double Unit = 50;

    private sealed record KeyDef(string Label, Key Key, double Width = 1);

    private static readonly KeyDef[][] Layout =
    {
        new[]
        {
            new KeyDef("Esc", Key.Escape), new KeyDef("F1", Key.F1), new KeyDef("F2", Key.F2), new KeyDef("F3", Key.F3), new KeyDef("F4", Key.F4),
            new KeyDef("F5", Key.F5), new KeyDef("F6", Key.F6), new KeyDef("F7", Key.F7), new KeyDef("F8", Key.F8), new KeyDef("F9", Key.F9),
            new KeyDef("F10", Key.F10), new KeyDef("F11", Key.F11), new KeyDef("F12", Key.F12), new KeyDef("PrtSc", Key.Snapshot), new KeyDef("Del", Key.Delete),
        },
        new[]
        {
            new KeyDef("`", Key.Oem3), new KeyDef("1", Key.D1), new KeyDef("2", Key.D2), new KeyDef("3", Key.D3), new KeyDef("4", Key.D4),
            new KeyDef("5", Key.D5), new KeyDef("6", Key.D6), new KeyDef("7", Key.D7), new KeyDef("8", Key.D8), new KeyDef("9", Key.D9),
            new KeyDef("0", Key.D0), new KeyDef("-", Key.OemMinus), new KeyDef("=", Key.OemPlus), new KeyDef("Backspace", Key.Back, 2),
        },
        new[]
        {
            new KeyDef("Tab", Key.Tab, 1.5), new KeyDef("Q", Key.Q), new KeyDef("W", Key.W), new KeyDef("E", Key.E), new KeyDef("R", Key.R),
            new KeyDef("T", Key.T), new KeyDef("Y", Key.Y), new KeyDef("U", Key.U), new KeyDef("I", Key.I), new KeyDef("O", Key.O),
            new KeyDef("P", Key.P), new KeyDef("[", Key.OemOpenBrackets), new KeyDef("]", Key.OemCloseBrackets), new KeyDef("\\", Key.OemPipe, 1.5),
        },
        new[]
        {
            new KeyDef("Caps", Key.CapsLock, 1.75), new KeyDef("A", Key.A), new KeyDef("S", Key.S), new KeyDef("D", Key.D), new KeyDef("F", Key.F),
            new KeyDef("G", Key.G), new KeyDef("H", Key.H), new KeyDef("J", Key.J), new KeyDef("K", Key.K), new KeyDef("L", Key.L),
            new KeyDef(";", Key.OemSemicolon), new KeyDef("'", Key.OemQuotes), new KeyDef("Enter", Key.Return, 2.25),
        },
        new[]
        {
            new KeyDef("Shift", Key.LeftShift, 2.25), new KeyDef("Z", Key.Z), new KeyDef("X", Key.X), new KeyDef("C", Key.C), new KeyDef("V", Key.V),
            new KeyDef("B", Key.B), new KeyDef("N", Key.N), new KeyDef("M", Key.M), new KeyDef(",", Key.OemComma), new KeyDef(".", Key.OemPeriod),
            new KeyDef("/", Key.OemQuestion), new KeyDef("Shift", Key.RightShift, 2.75),
        },
        new[]
        {
            new KeyDef("Ctrl", Key.LeftCtrl, 1.5), new KeyDef("Alt", Key.LeftAlt, 1.5), new KeyDef("Space", Key.Space, 6.5),
            new KeyDef("Alt", Key.RightAlt, 1.5), new KeyDef("Ctrl", Key.RightCtrl, 1.5),
            new KeyDef("\u2190", Key.Left), new KeyDef("\u2191", Key.Up), new KeyDef("\u2193", Key.Down), new KeyDef("\u2192", Key.Right),
        },
    };

    private readonly Dictionary<Key, Border> _tiles = new();
    private readonly HashSet<Key> _tested = new();
    private readonly TextBlock _status = new() { Margin = new Thickness(0, 14, 0, 0), FontSize = 14 };

    public KeyboardTestWindow()
    {
        Title = "Keyboard test";
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("BgBrush");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("TextBrush");
        Width = 1010;
        Height = 480;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "Press every key. Each one turns green when it works. A key that never lights up is dead or broken.",
            Foreground = Brush("MutedBrush"),
            Margin = new Thickness(0, 0, 0, 14),
        });

        foreach (var row in Layout)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 4) };
            foreach (var def in row)
            {
                var tile = new Border
                {
                    Width = def.Width * Unit - 4,
                    Height = Unit - 4,
                    Margin = new Thickness(2),
                    CornerRadius = new CornerRadius(6),
                    Background = Brush("Panel2Brush"),
                    BorderBrush = Brush("LineBrush"),
                    BorderThickness = new Thickness(1),
                    Child = new TextBlock
                    {
                        Text = def.Label,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontSize = def.Label.Length > 2 ? 11 : 14,
                    },
                };
                _tiles[def.Key] = tile;
                panel.Children.Add(tile);
            }

            root.Children.Add(panel);
        }

        root.Children.Add(_status);
        var close = new Button { Content = "Close", Style = (Style)Application.Current.FindResource("SecondaryButton"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(20, 7, 20, 7) };
        close.Click += (_, _) => Close();
        root.Children.Add(close);
        Content = root;
        UpdateStatus();

        PreviewKeyDown += OnKeyDown;
        PreviewKeyUp += OnKeyUp;
    }

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);

    private static Key Normalise(KeyEventArgs e) => e.Key switch
    {
        Key.System => e.SystemKey,
        Key.ImeProcessed => e.ImeProcessedKey,
        _ => e.Key,
    };

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        var key = Normalise(e);
        if (_tiles.TryGetValue(key, out var tile))
        {
            _tested.Add(key);
            tile.Background = Brush("OkBrush");
            UpdateStatus();
        }

        // Keep Alt, F10 and similar keys from triggering window or system behaviour while testing.
        e.Handled = true;
    }

    private void OnKeyUp(object sender, KeyEventArgs e)
    {
        if (_tiles.TryGetValue(Normalise(e), out var tile) && _tested.Contains(Normalise(e)))
        {
            tile.Background = new SolidColorBrush(Color.FromRgb(21, 128, 61));
        }

        e.Handled = true;
    }

    private void UpdateStatus() => _status.Text = $"{_tested.Count} of {_tiles.Count} keys tested. The Windows key and Fn key cannot be seen by programs.";
}
