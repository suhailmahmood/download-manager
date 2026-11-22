using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EDM.App.Controls;

/// <summary>Attached behavior: <c>app:Numeric.Only="True"</c> makes a TextBox accept digits only (typing, space, paste, IME).</summary>
public static class Numeric
{
    public static readonly DependencyProperty OnlyProperty =
        DependencyProperty.RegisterAttached("Only", typeof(bool), typeof(Numeric), new PropertyMetadata(false, OnChanged));

    public static bool GetOnly(DependencyObject d) => (bool)d.GetValue(OnlyProperty);
    public static void SetOnly(DependencyObject d, bool v) => d.SetValue(OnlyProperty, v);

    static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox t) return;
        if ((bool)e.NewValue)
        {
            t.PreviewTextInput += Input;
            t.PreviewKeyDown += KeyDown;
            DataObject.AddPastingHandler(t, Paste);
            InputMethod.SetIsInputMethodEnabled(t, false);
            if (t.MaxLength == 0) t.MaxLength = 6;
        }
        else
        {
            t.PreviewTextInput -= Input;
            t.PreviewKeyDown -= KeyDown;
            DataObject.RemovePastingHandler(t, Paste);
        }
    }

    static bool Digits(string? s) => !string.IsNullOrEmpty(s) && s.All(char.IsAsciiDigit);
    static void Input(object s, TextCompositionEventArgs e) => e.Handled = !Digits(e.Text);
    static void KeyDown(object s, KeyEventArgs e) { if (e.Key == Key.Space) e.Handled = true; }
    static void Paste(object s, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string t || !Digits(t.Trim())) { e.CancelCommand(); return; }
        if (t != t.Trim()) { e.CancelCommand(); ((TextBox)s).SelectedText = t.Trim(); }
    }
}
