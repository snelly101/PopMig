using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace MailBridge.App;

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => value is not true;
}

/// <summary>Collapsed for null, an empty string or zero; visible otherwise.</summary>
public sealed class EmptyToCollapsedConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        null => Visibility.Collapsed,
        string s when s.Length == 0 => Visibility.Collapsed,
        int n when n == 0 => Visibility.Collapsed,
        long n when n == 0 => Visibility.Collapsed,
        _ => Visibility.Visible,
    };
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}

/// <summary>Maps a state (account state, readiness, severity, step state, true/false) to the theme's ok / warning / error colour.</summary>
public sealed class StateToBrushConverter : IValueConverter
{
    public static string KeyFor(object? value) => (value?.ToString() ?? "") switch
    {
        "connected" or "Ready" or "Passed" or "True" or "Healthy" => "OkBrush",
        "auth-required" or "unavailable" or "quota" or "NotReady" or "Error" or "False" or "Disconnected" or "Offline" or "OutlookUnavailable" or "SafetyStop" => "ErrorBrush",
        "Warning" or "ReadyWithAcknowledgedExceptions" or "Attention" or "disabled" or "Paused" or "WaitingForUser" => "WarnBrush",
        "Backfilling" or "Reconciling" or "Running" or "Information" or "Info" => "AccentBrush",
        _ => "TextSecondaryBrush",
    };

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Application.Current?.TryFindResource(KeyFor(value)) as Brush ?? Brushes.Gray;
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => Binding.DoNothing;
}
