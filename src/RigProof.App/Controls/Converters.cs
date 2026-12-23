using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using RigProof.Core.Models;

namespace RigProof.App.Controls;

internal static class Palette
{
    public static Brush Get(string key) => (Brush)Application.Current.FindResource(key);
}

/// <summary>Maps a component status to its colour.</summary>
public sealed class StatusToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ComponentStatus.Pass => Palette.Get("OkBrush"),
        ComponentStatus.Warning => Palette.Get("WarnBrush"),
        ComponentStatus.Fail => Palette.Get("BadBrush"),
        ComponentStatus.Error => Palette.Get("ErrBrush"),
        ComponentStatus.Running => Palette.Get("AccentBrush"),
        _ => Palette.Get("NeutralBrush"),
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Short label shown in the status chip.</summary>
public sealed class StatusToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        ComponentStatus.Pass => "PASS",
        ComponentStatus.Warning => "CHECK",
        ComponentStatus.Fail => "FAIL",
        ComponentStatus.NotPresent => "NOT PRESENT",
        ComponentStatus.Skipped => "SKIPPED",
        ComponentStatus.Error => "TEST ERROR",
        ComponentStatus.Running => "RUNNING",
        _ => "WAITING",
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class SeverityToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        Severity.Critical => Palette.Get("BadBrush"),
        Severity.Warning => Palette.Get("WarnBrush"),
        _ => Palette.Get("AccentBrush"),
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class VerdictToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        Verdict.Healthy => Palette.Get("OkBrush"),
        Verdict.Caution => Palette.Get("WarnBrush"),
        _ => Palette.Get("BadBrush"),
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}

/// <summary>Collapses an element when the bound value is null, empty text, or false. Pass "invert" to flip.</summary>
public sealed class VisibleWhenConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var has = value switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            int i => i > 0,
            System.Collections.ICollection c => c.Count > 0,
            _ => true,
        };

        if (parameter is "invert")
        {
            has = !has;
        }

        return has ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
