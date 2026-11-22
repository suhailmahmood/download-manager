using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EDM.App.Controls;

/// <summary>Attached behavior: <c>app:Hex.Only="True"</c> keeps a TextBox in the form #RRGGBB: hex digits only, upper-cased, '#' added for you. Empty is allowed.</summary>
public static class Hex
{
    public static readonly DependencyProperty OnlyProperty =
        DependencyProperty.RegisterAttached("Only", typeof(bool), typeof(Hex), new PropertyMetadata(false, OnChanged));

    public static bool GetOnly(DependencyObject d) => (bool)d.GetValue(OnlyProperty);
    public static void SetOnly(DependencyObject d, bool v) => d.SetValue(OnlyProperty, v);

    static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox t) return;
        if ((bool)e.NewValue)
        {
            t.PreviewTextInput += Input;
            t.TextChanged += Changed;
            InputMethod.SetIsInputMethodEnabled(t, false);
            t.MaxLength = 7;
        }
        else { t.PreviewTextInput -= Input; t.TextChanged -= Changed; }
    }

    static void Input(object s, TextCompositionEventArgs e) => e.Handled = !e.Text.All(c => c == '#' || Uri.IsHexDigit(c));

    static string Normalize(string text)
    {
        var sb = new System.Text.StringBuilder("#");
        foreach (var c in text) if (Uri.IsHexDigit(c) && sb.Length < 7) sb.Append(char.ToUpperInvariant(c));
        return sb.Length == 1 ? "" : sb.ToString();
    }

    static void Changed(object s, TextChangedEventArgs e)
    {
        var t = (TextBox)s;
        var n = Normalize(t.Text);
        if (n == t.Text) return;
        int caret = Math.Clamp(t.CaretIndex + n.Length - t.Text.Length, 0, n.Length);
        t.Text = n; t.CaretIndex = caret;
    }
}
