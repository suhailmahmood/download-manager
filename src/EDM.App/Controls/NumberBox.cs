using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace EDM.App.Controls;

/// <summary>Whole-number box with up/down buttons (also the Up/Down keys and the mouse wheel). Digits only; clamped to Minimum..Maximum when it loses focus.</summary>
public class NumberBox : TextBox
{
    public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(nameof(Minimum), typeof(long), typeof(NumberBox), new PropertyMetadata(0L));
    public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(long), typeof(NumberBox), new PropertyMetadata(999999999L));
    public static readonly DependencyProperty StepProperty = DependencyProperty.Register(nameof(Step), typeof(long), typeof(NumberBox), new PropertyMetadata(1L));

    public long Minimum { get => (long)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public long Maximum { get => (long)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public long Step { get => (long)GetValue(StepProperty); set => SetValue(StepProperty, value); }

    static NumberBox() => DefaultStyleKeyProperty.OverrideMetadata(typeof(NumberBox), new FrameworkPropertyMetadata(typeof(NumberBox)));

    public NumberBox()
    {
        Numeric.SetOnly(this, true);
        LostKeyboardFocus += (_, _) => Clamp();
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Up) { Nudge(Step); e.Handled = true; }
            else if (e.Key == Key.Down) { Nudge(-Step); e.Handled = true; }
        };
        PreviewMouseWheel += (_, e) => { if (IsKeyboardFocused) { Nudge(e.Delta > 0 ? Step : -Step); e.Handled = true; } };
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        if (GetTemplateChild("PART_Up") is RepeatButton up) up.Click += (_, _) => Nudge(Step);
        if (GetTemplateChild("PART_Down") is RepeatButton down) down.Click += (_, _) => Nudge(-Step);
    }

    void Nudge(long by)
    {
        long.TryParse(Text, out var v);
        v = Math.Clamp(v + by, Minimum, Maximum);
        Text = v.ToString();
        CaretIndex = Text.Length;
    }

    void Clamp()
    {
        if (Text.Length == 0) return; // empty stays empty: the form reports it
        if (!long.TryParse(Text, out var v)) v = Minimum;
        var c = Math.Clamp(v, Minimum, Maximum);
        if (c != v) Text = c.ToString();
    }
}
