using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;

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

/// <summary>
/// Colours an element by a state (account state, readiness, severity, step state, true/false) with the theme's
/// ok, warning, error or accent brush. The brush is attached as a resource reference, not as a value, so it is
/// looked up again when the theme is switched: nothing keeps the colour of the previous theme.
/// </summary>
public static class StateColour
{
    public static string KeyFor(object? value) => (value?.ToString() ?? "") switch
    {
        "connected" or "Ready" or "Passed" or "True" or "Healthy" => "OkBrush",
        "auth-required" or "unavailable" or "quota" or "NotReady" or "Error" or "False" or "Disconnected" or "Offline" or "OutlookUnavailable" or "SafetyStop" => "ErrorBrush",
        "Warning" or "ReadyWithAcknowledgedExceptions" or "Attention" or "disabled" or "Paused" or "WaitingForUser" => "WarnBrush",
        "Backfilling" or "Reconciling" or "Running" or "Information" or "Info" => "AccentBrush",
        _ => "TextSecondaryBrush",
    };

    /// <summary>Text colour of a TextBlock (or any element with text) by state.</summary>
    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.RegisterAttached("Foreground", typeof(object), typeof(StateColour),
        new PropertyMetadata(null, (d, e) => { if (d is FrameworkElement fe) fe.SetResourceReference(TextElement.ForegroundProperty, KeyFor(e.NewValue)); }));
    public static object? GetForeground(DependencyObject d) => d.GetValue(ForegroundProperty);
    public static void SetForeground(DependencyObject d, object? value) => d.SetValue(ForegroundProperty, value);

    /// <summary>Fill of a shape (the state dots) by state.</summary>
    public static readonly DependencyProperty FillProperty = DependencyProperty.RegisterAttached("Fill", typeof(object), typeof(StateColour),
        new PropertyMetadata(null, (d, e) => { if (d is Shape shape) shape.SetResourceReference(Shape.FillProperty, KeyFor(e.NewValue)); }));
    public static object? GetFill(DependencyObject d) => d.GetValue(FillProperty);
    public static void SetFill(DependencyObject d, object? value) => d.SetValue(FillProperty, value);

    /// <summary>
    /// State of a table cell's text. The brush is put into <see cref="BrushProperty"/> and the "StateCell" style
    /// applies it only while the row is not selected, so the text of a selected row is as readable as its neighbours.
    /// </summary>
    public static readonly DependencyProperty KeyProperty = DependencyProperty.RegisterAttached("Key", typeof(object), typeof(StateColour),
        new PropertyMetadata(null, (d, e) => { if (d is FrameworkElement fe) fe.SetResourceReference(BrushProperty, KeyFor(e.NewValue)); }));
    public static object? GetKey(DependencyObject d) => d.GetValue(KeyProperty);
    public static void SetKey(DependencyObject d, object? value) => d.SetValue(KeyProperty, value);

    /// <summary>Never null: a state without a key is drawn in a neutral grey, not invisibly.</summary>
    public static readonly DependencyProperty BrushProperty = DependencyProperty.RegisterAttached("Brush", typeof(Brush), typeof(StateColour), new PropertyMetadata(Brushes.Gray));
    public static Brush? GetBrush(DependencyObject d) => (Brush?)d.GetValue(BrushProperty);
    public static void SetBrush(DependencyObject d, Brush? value) => d.SetValue(BrushProperty, value);
}
