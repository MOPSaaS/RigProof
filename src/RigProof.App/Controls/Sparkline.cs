using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace RigProof.App.Controls;

/// <summary>A tiny line chart. Draws the values scaled between their minimum and maximum.</summary>
public sealed class Sparkline : FrameworkElement
{
    public static readonly DependencyProperty ValuesProperty = DependencyProperty.Register(
        nameof(Values), typeof(IEnumerable<double>), typeof(Sparkline),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    // IEnumerable rather than double[]: XAML treats array-typed properties as collections and rejects bindings to them.
    public IEnumerable<double>? Values
    {
        get => (IEnumerable<double>?)GetValue(ValuesProperty);
        set => SetValue(ValuesProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
        => new(double.IsInfinity(availableSize.Width) ? 300 : availableSize.Width, 70);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        dc.DrawRoundedRectangle(Palette.Get("PanelBrush"), new Pen(Palette.Get("LineBrush"), 1), new Rect(0.5, 0.5, w - 1, h - 1), 6, 6);

        var values = Values?.ToArray();
        if (values is null || values.Length < 2)
        {
            return;
        }

        const double pad = 8;
        var min = values.Min();
        var max = values.Max();
        var span = Math.Max(1e-9, max - min);

        var geometry = new StreamGeometry();
        using (var ctx = geometry.Open())
        {
            for (var i = 0; i < values.Length; i++)
            {
                var x = pad + (w - 2 * pad) * i / (values.Length - 1);
                var y = h - pad - (h - 2 * pad) * (values[i] - min) / span;
                if (i == 0)
                {
                    ctx.BeginFigure(new Point(x, y), false, false);
                }
                else
                {
                    ctx.LineTo(new Point(x, y), true, true);
                }
            }
        }

        geometry.Freeze();
        dc.DrawGeometry(null, new Pen(Palette.Get("AccentBrush"), 2) { LineJoin = PenLineJoin.Round }, geometry);

        var label = new FormattedText(
            max.ToString("0.#", CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface("Segoe UI"),
            10,
            Palette.Get("MutedBrush"),
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
        dc.DrawText(label, new Point(w - label.Width - 6, 2));
    }
}
