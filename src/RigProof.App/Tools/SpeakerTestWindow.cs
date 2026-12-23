using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using RigProof.Core.Tests;

namespace RigProof.App.Tools;

/// <summary>Plays a short tone from the left, right or both speakers so the buyer can hear them.</summary>
public sealed class SpeakerTestWindow : Window
{
    private readonly TextBlock _message = new() { Margin = new Thickness(0, 14, 0, 0) };
    private readonly Button[] _buttons;
    private readonly CancellationTokenSource _cts = new();

    public SpeakerTestWindow()
    {
        Title = "Speaker test";
        Background = (System.Windows.Media.Brush)Application.Current.FindResource("BgBrush");
        Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("TextBrush");
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = "Play a tone and listen. It should come from the side you pick, with no crackle, buzz or distortion. "
                   + "Raise the volume first, and try the headphone jack too if there is one.",
            Foreground = (System.Windows.Media.Brush)Application.Current.FindResource("MutedBrush"),
        });

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 16, 0, 0) };
        _buttons = new[]
        {
            MakeButton("Left speaker", ToneChannel.Left),
            MakeButton("Right speaker", ToneChannel.Right),
            MakeButton("Both", ToneChannel.Both),
        };
        foreach (var b in _buttons)
        {
            row.Children.Add(b);
        }

        root.Children.Add(row);
        root.Children.Add(_message);
        Content = root;
        Closed += (_, _) => _cts.Cancel();
    }

    private Button MakeButton(string text, ToneChannel channel)
    {
        var button = new Button
        {
            Content = text,
            Style = (Style)Application.Current.FindResource("SecondaryButton"),
            Margin = new Thickness(0, 0, 10, 0),
            Padding = new Thickness(16, 9, 16, 9),
        };
        button.Click += async (_, _) =>
        {
            foreach (var b in _buttons)
            {
                b.IsEnabled = false;
            }

            _message.Text = $"Playing: {text.ToLowerInvariant()}";
            try
            {
                await AudioTonePlayer.PlayAsync(channel, 880, TimeSpan.FromMilliseconds(900), 0.3, _cts.Token);
                _message.Text = "Done. Did it come from the right place and sound clean?";
            }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or OperationCanceledException)
            {
                _message.Text = "Could not play sound: no working audio output was found.";
            }
            finally
            {
                foreach (var b in _buttons)
                {
                    b.IsEnabled = true;
                }
            }
        };
        return button;
    }
}
