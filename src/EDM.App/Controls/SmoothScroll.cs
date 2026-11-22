using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace EDM.App.Controls;

/// <summary>
/// Wheel scrolling for every ScrollViewer: the distance follows the wheel delta (WPF scrolls a fixed step per event, which
/// races on a touchpad that sends many small deltas) and the offset eases toward the target instead of jumping.
/// </summary>
static class SmoothScroll
{
    const double PixelsPerNotch = 90;   // one 120-delta mouse notch
    const double MaxNotchesPerEvent = 3;  // a touchpad flick can open with one 35-notch delta; spread such bursts over the events that follow
    const double MouseEase = 0.09;      // time constant of the glide after a mouse notch
    const double PadEase = 0.02;        // a touchpad is already smooth: follow the fingers almost directly

    sealed class State { public double Target, Current, S1, S2, S3, Ease = MouseEase; public bool Running; public DateTime Last; }
    static readonly ConditionalWeakTable<ScrollViewer, State> States = new();

    /// <summary>Set to true on a ScrollViewer to keep WPF's native wheel scrolling.</summary>
    public static readonly DependencyProperty DisabledProperty =
        DependencyProperty.RegisterAttached("Disabled", typeof(bool), typeof(SmoothScroll), new PropertyMetadata(false));
    public static bool GetDisabled(DependencyObject o) => (bool)o.GetValue(DisabledProperty);
    public static void SetDisabled(DependencyObject o, bool v) => o.SetValue(DisabledProperty, v);

    public static void Install() =>
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnWheel));

    static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        if (GetDisabled(sv)) return;
        if (Keyboard.Modifiers != ModifierKeys.None || sv.ScrollableHeight <= 0) return;
        // the innermost scrollable viewer under the pointer gets the wheel
        for (var d = e.OriginalSource as DependencyObject; d != null; d = VisualParent(d))
        {
            if (d is ScrollViewer inner && inner.ScrollableHeight > 0) { if (!ReferenceEquals(inner, sv)) return; break; }
        }
        var st = States.GetValue(sv, _ => new State());
        if (!st.Running || Moved(sv, st)) { st.Current = st.Target = st.S1 = st.S2 = st.S3 = sv.VerticalOffset; }
        st.Target = Math.Clamp(st.Target - Math.Clamp(e.Delta / 120.0, -MaxNotchesPerEvent, MaxNotchesPerEvent) * PixelsPerNotch, 0, sv.ScrollableHeight);
        st.Ease = Math.Abs(e.Delta) % 120 == 0 ? MouseEase : PadEase;
        e.Handled = true;
        if (st.Running) return;
        st.Running = true;
        st.Last = DateTime.UtcNow;
        void Frame(object? s, EventArgs a)
        {
            var now = DateTime.UtcNow;
            double dt = Math.Min(0.05, (now - st.Last).TotalSeconds);
            if (dt < 0.005) return;   // rendering can tick several times per frame
            st.Last = now;
            if (Moved(sv, st) || !sv.IsLoaded) { Stop(); return; }   // moved by something else (scrollbar drag, keyboard)
            double target = Math.Clamp(st.Target, 0, sv.ScrollableHeight);
            st.Current += (target - st.Current) * (1 - Math.Exp(-dt / st.Ease));
            if (Math.Abs(target - st.Current) < 0.5) { st.Current = target; Set(sv, st, target); Stop(); return; }
            Set(sv, st, st.Current);
        }
        void Stop() { st.Running = false; CompositionTarget.Rendering -= Frame; }
        CompositionTarget.Rendering += Frame;
    }

    // the viewer reports a new offset only after its next layout pass, so it trails what we set by a frame or two:
    // only an offset that matches none of the recent values was moved by someone else
    static void Set(ScrollViewer sv, State st, double v) { st.S3 = st.S2; st.S2 = st.S1; st.S1 = v; sv.ScrollToVerticalOffset(v); }
    static bool Moved(ScrollViewer sv, State st)
    {
        double o = sv.VerticalOffset;
        return Math.Abs(o - st.S1) > 3 && Math.Abs(o - st.S2) > 3 && Math.Abs(o - st.S3) > 3;
    }

    static DependencyObject? VisualParent(DependencyObject d) =>
        d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
}
