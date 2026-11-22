using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace EDM.App.Controls;

/// <summary>A small themed color picker: saturation/value square plus a hue strip. Writes #RRGGBB into the target box as you drag.</summary>
static class ColorPickerPopup
{
    const double W = 220, H = 150, HueH = 16;

    public static void Show(FrameworkElement anchor, TextBox target)
    {
        var start = ThemeService.Parse(target.Text.Trim(), ThemeService.SystemAccent());
        var (hue, sat, val) = new Rgb(start.R, start.G, start.B).ToHsv();

        var hueFill = new Rectangle { Width = W, Height = H };
        var white = new Rectangle { Width = W, Height = H, Fill = new LinearGradientBrush(Colors.White, Colors.Transparent, new Point(0, 0), new Point(1, 0)) };
        var black = new Rectangle { Width = W, Height = H, Fill = new LinearGradientBrush(Colors.Transparent, Colors.Black, new Point(0, 0), new Point(0, 1)) };
        var knob = Knob();
        var square = new Canvas { Width = W, Height = H, Background = Brushes.Transparent, Cursor = Cursors.Cross, ClipToBounds = true };
        square.Children.Add(hueFill); square.Children.Add(white); square.Children.Add(black); square.Children.Add(knob);

        var strip = new Canvas { Width = W, Height = HueH, Background = Brushes.Transparent, Margin = new Thickness(0, 10, 0, 0), Cursor = Cursors.Hand };
        var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++) rainbow.GradientStops.Add(new GradientStop(FromHsv(i * 60, 1, 1), i / 6.0));
        strip.Children.Add(new Rectangle { Width = W, Height = HueH, RadiusX = 4, RadiusY = 4, Fill = rainbow });
        var hueKnob = Knob();
        strip.Children.Add(hueKnob);

        var swatch = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 10, 0) };
        swatch.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        var hex = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontFamily = new FontFamily("Consolas") };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };
        row.Children.Add(swatch); row.Children.Add(hex);

        var panel = new StackPanel();
        panel.Children.Add(square); panel.Children.Add(strip); panel.Children.Add(row);
        var card = new Border { Padding = new Thickness(12), CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = panel, Margin = new Thickness(8) };
        card.SetResourceReference(Border.BackgroundProperty, "PopupBrush"); // opaque: its own popup has nothing behind it to blend with
        card.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        hex.SetResourceReference(TextBlock.ForegroundProperty, "FgBrush");
        card.Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.35 };

        void Apply(bool write)
        {
            var c = FromHsv(hue, sat, val);
            hueFill.Fill = new SolidColorBrush(FromHsv(hue, 1, 1));
            Canvas.SetLeft(knob, sat * W - 7); Canvas.SetTop(knob, (1 - val) * H - 7);
            Canvas.SetLeft(hueKnob, hue / 360 * W - 7); Canvas.SetTop(hueKnob, HueH / 2 - 7);
            swatch.Background = new SolidColorBrush(c);
            var t = $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            hex.Text = t;
            if (write) target.Text = t;
        }
        void DragSquare(MouseEventArgs e)
        {
            var p = e.GetPosition(square);
            sat = Math.Clamp(p.X / W, 0, 1); val = 1 - Math.Clamp(p.Y / H, 0, 1); Apply(true);
        }
        void DragHue(MouseEventArgs e) { hue = Math.Clamp(e.GetPosition(strip).X / W, 0, 1) * 359.999; Apply(true); }
        Wire(square, DragSquare);
        Wire(strip, DragHue);
        Apply(false);

        var popup = new Popup { PlacementTarget = anchor, Placement = PlacementMode.Bottom, StaysOpen = false, AllowsTransparency = true, PopupAnimation = PopupAnimation.Fade, Child = card };
        popup.IsOpen = true;
    }

    static void Wire(UIElement el, Action<MouseEventArgs> drag)
    {
        el.MouseLeftButtonDown += (_, e) => { el.CaptureMouse(); drag(e); };
        el.MouseMove += (_, e) => { if (el.IsMouseCaptured) drag(e); };
        el.MouseLeftButtonUp += (_, _) => el.ReleaseMouseCapture();
    }

    static Ellipse Knob() => new()
    {
        Width = 14, Height = 14, Stroke = Brushes.White, StrokeThickness = 2, IsHitTestVisible = false,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 3, ShadowDepth = 0, Opacity = 0.8 },
    };

    static Color FromHsv(double h, double s, double v)
    {
        var c = Rgb.FromHsv(h, s, v);
        return Color.FromRgb(c.R, c.G, c.B);
    }
}
