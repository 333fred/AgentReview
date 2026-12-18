using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;

namespace CopilotWorkspaces.Desktop.Editor;

/// <summary>
/// A vertical scroll bar for a <see cref="DocumentSurface"/> that maps the whole document onto its height. It marks
/// changed rows where they are, and positions absolutely: pressing anywhere centers that part of the
/// document, and pressing a mark moves the cursor to it.
/// </summary>
internal sealed class OverviewRuler : Control
{
    private const double MarkSlop = 3;
    private const double MinimumMarkHeight = 2;

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#161b22"));
    private static readonly IBrush ThumbBrush = new SolidColorBrush(Color.FromArgb(0x38, 0xC9, 0xD1, 0xD9));
    private static readonly IPen ThumbPen = new Pen(new SolidColorBrush(Color.FromArgb(0x60, 0xC9, 0xD1, 0xD9)), 1);
    private static readonly IBrush AddedBrush = new SolidColorBrush(Color.Parse("#3fb950"));
    private static readonly IBrush RemovedBrush = new SolidColorBrush(Color.Parse("#f85149"));
    private static readonly IBrush ModifiedBrush = new SolidColorBrush(Color.Parse("#58a6ff"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#BF616A"));
    private static readonly IBrush WarningBrush = new SolidColorBrush(Color.Parse("#EBCB8B"));

    private DocumentSurface? _surface;
    private bool _dragging;

    public OverviewRuler()
    {
        Width = 14;
        Cursor = new Cursor(StandardCursorType.Arrow);
    }

    public DocumentSurface? Surface
    {
        get => _surface;
        set
        {
            if (ReferenceEquals(_surface, value))
                return;
            if (_surface is { } old)
            {
                old.ScrollInvalidated -= Changed;
                old.OverviewChanged -= InvalidateVisual;
            }

            _surface = value;
            if (value is not null)
            {
                value.ScrollInvalidated += Changed;
                value.OverviewChanged += InvalidateVisual;
            }

            InvalidateVisual();
        }
    }

    private void Changed(object? sender, EventArgs args) => InvalidateVisual();

    public override void Render(DrawingContext context)
    {
        var bounds = new Rect(Bounds.Size);
        context.FillRectangle(TrackBrush, bounds);
        if (_surface is not { } surface || Scale(surface) is not { } scale)
            return;

        foreach (var mark in surface.OverviewMarks)
        {
            var top = mark.Top * scale;
            var height = Math.Max(MinimumMarkHeight, mark.Height * scale);
            // Diagnostics sit at the right edge, over any change they fall in.
            var (left, width) = mark.Kind is OverviewKind.Error or OverviewKind.Warning ? (bounds.Width - 5, 4.0) : (3, bounds.Width - 6);
            context.FillRectangle(BrushFor(mark.Kind), new Rect(left, Math.Min(top, bounds.Height - height), width, height));
        }

        var thumbTop = surface.Offset.Y * scale;
        var thumbHeight = Math.Max(16, surface.Viewport.Height * scale);
        context.DrawRectangle(ThumbBrush, ThumbPen,
            new Rect(0.5, Math.Min(thumbTop, bounds.Height - thumbHeight) + 0.5, bounds.Width - 1, thumbHeight - 1));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_surface is not { } surface || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        var y = e.GetPosition(this).Y;
        if (MarkAt(surface, y) is { } mark)
        {
            surface.RevealMark(mark);
        }
        else
        {
            _dragging = true;
            e.Pointer.Capture(this);
            ScrollTo(surface, y);
        }

        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_surface is not { } surface)
            return;

        var y = e.GetPosition(this).Y;
        if (_dragging)
        {
            ScrollTo(surface, y);
            return;
        }

        ToolTip.SetTip(this, MarkAt(surface, y) is { } mark ? Describe(mark) : null);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (!_dragging)
            return;
        _dragging = false;
        e.Pointer.Capture(null);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _dragging = false;
    }

    /// <summary>Centers the part of the document at <paramref name="y"/> on the ruler.</summary>
    private void ScrollTo(DocumentSurface surface, double y)
    {
        if (Scale(surface) is not { } scale)
            return;
        surface.Offset = new(surface.Offset.X, y / scale - surface.Viewport.Height / 2);
    }

    /// <summary>The mark drawn nearest <paramref name="y"/>, within a few pixels.</summary>
    private OverviewMark? MarkAt(DocumentSurface surface, double y)
    {
        if (Scale(surface) is not { } scale)
            return null;

        OverviewMark? best = null;
        var bestDistance = double.MaxValue;
        foreach (var mark in surface.OverviewMarks)
        {
            var top = mark.Top * scale;
            var bottom = top + Math.Max(MinimumMarkHeight, mark.Height * scale);
            var distance = y < top ? top - y : y > bottom ? y - bottom : 0;
            if (distance <= MarkSlop && distance < bestDistance)
            {
                best = mark;
                bestDistance = distance;
            }
        }

        return best;
    }

    /// <summary>Ruler pixels per document pixel, or null when there's nothing to scroll.</summary>
    private double? Scale(DocumentSurface surface)
    {
        var extent = Math.Max(surface.Extent.Height, surface.Viewport.Height);
        return extent > 0 && Bounds.Height > 0 ? Bounds.Height / extent : null;
    }

    private static string Describe(OverviewMark mark) => mark.Kind switch
    {
        OverviewKind.Added => "Added lines",
        OverviewKind.Removed => "Removed lines",
        OverviewKind.Error => "Error",
        OverviewKind.Warning => "Warning",
        _ => "Changed lines",
    };

    private static IBrush BrushFor(OverviewKind kind) => kind switch
    {
        OverviewKind.Added => AddedBrush,
        OverviewKind.Removed => RemovedBrush,
        OverviewKind.Error => ErrorBrush,
        OverviewKind.Warning => WarningBrush,
        _ => ModifiedBrush,
    };
}
