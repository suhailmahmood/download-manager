using System.Windows;
using System.Windows.Media;

namespace EDM.App.Controls;

/// <summary>Paints the byte ranges of the file: fetched parts in the soft accent, the spot each connection is writing at in the accent color.</summary>
public sealed class SegmentMap : FrameworkElement
{
    static readonly Pen Edge = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x70, 0, 0, 0)), 1));
    static Pen Frozen(Pen p) { p.Freeze(); return p; }

    SegmentInfo[] _segs = Array.Empty<SegmentInfo>();
    long _total;
    double _fraction;
    Brush? _done, _live, _dim;

    /// <summary>Takes a new snapshot; repaints only when it, or the theme's colors, differ from what is drawn.</summary>
    public void Set(SegmentInfo[] segs, long total, double fraction)
    {
        var (done, live, dim) = Brushes3();
        if (total == _total && fraction == _fraction && segs.AsSpan().SequenceEqual(_segs)
            && done == _done && live == _live && dim == _dim) return;
        _segs = segs; _total = total; _fraction = fraction;
        InvalidateVisual();
    }

    (Brush, Brush, Brush) Brushes3() => (
        (Brush)(TryFindResource("AccentSoftBrush") ?? Brushes.Gray),
        (Brush)(TryFindResource("AccentBrush") ?? Brushes.White),
        (Brush)(TryFindResource("TrackBrush") ?? Brushes.Gray));

    protected override void OnRender(DrawingContext dc)
    {
        var (done, live, dim) = Brushes3();
        _done = done; _live = live; _dim = dim;
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0) return;
        dc.DrawRoundedRectangle(dim, null, new Rect(0, 0, w, h), 3, 3);
        if (_total <= 0 || _segs.Length == 0)
        {
            if (_fraction > 0) dc.DrawRoundedRectangle(done, null, new Rect(0, 0, w * Math.Min(1, _fraction), h), 3, 3);
            return;
        }
        foreach (var s in _segs)
        {
            double x0 = w * s.Start / _total, x1 = w * s.Pos / _total, x2 = w * s.End / _total;
            if (x1 > x0) dc.DrawRectangle(done, null, new Rect(x0, 0, Math.Max(1, x1 - x0), h));
            if (s.Active && x2 > x1) dc.DrawRectangle(live, null, new Rect(x1, 0, Math.Max(2, Math.Min(6, x2 - x1)), h));
        }
        // lines closer than 4px would merge into a black block (the small audio track packs many segments into a sliver)
        double last = -10;
        foreach (var s in _segs)
        {
            double x = Math.Round(w * s.Start / _total) + 0.5;
            if (x > 1 && x - last >= 4) { dc.DrawLine(Edge, new Point(x, 0), new Point(x, h)); last = x; }
        }
    }
}
