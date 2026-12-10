using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MailBridge.App;

/// <summary>
/// The body of a page that sits directly inside a vertical <see cref="ScrollViewer"/>: a Grid that fills the
/// visible area when there is room (so a table in a star row takes the space that is left and keeps its own
/// scrolling) and becomes as high as its content needs when there is not (so the page scrolls instead of
/// squeezing a table to nothing or pushing a card off the window).
///
/// A ScrollViewer measures its content with unlimited height, which would let every table grow to its full
/// length. This grid measures itself against the height of the visible area instead; the plain Grid rules then
/// give exactly the height that is needed: the visible height, or the fixed rows plus the minimum heights of
/// the star rows when that is more.
/// </summary>
public sealed class FillGrid : Grid
{
    /// <summary>Used for the very first layout pass, before the visible area has a height.</summary>
    private const double FirstPassHeight = 480;

    private ScrollViewer? _viewer;

    public FillGrid()
    {
        Unloaded += (_, _) => Detach();
    }

    private void Detach()
    {
        if (_viewer != null) _viewer.ScrollChanged -= OnScrollChanged;
        _viewer = null;
    }

    private ScrollViewer? Viewer()
    {
        if (_viewer != null) return _viewer;
        for (var d = VisualTreeHelper.GetParent(this); d != null; d = VisualTreeHelper.GetParent(d))
        {
            if (d is not ScrollViewer viewer) continue;
            _viewer = viewer;
            viewer.ScrollChanged += OnScrollChanged;
            break;
        }
        return _viewer;
    }

    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Only a change of the visible height matters; a change of the content's own height must not loop back.
        if (e.ViewportHeightChange != 0) InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (!double.IsInfinity(constraint.Height)) return base.MeasureOverride(constraint);
        var visible = Viewer() is { ViewportHeight: > 0 } viewer ? viewer.ViewportHeight : FirstPassHeight;
        return base.MeasureOverride(new Size(constraint.Width, visible));
    }
}
