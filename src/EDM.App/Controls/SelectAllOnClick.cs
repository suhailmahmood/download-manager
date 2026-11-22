using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EDM.App.Controls;

/// <summary>
/// <c>app:SelectAllOnClick.Enabled="True"</c> on a TextBox: a click that gives it focus selects all its text, so a click
/// then Ctrl+C copies the whole value, and the start of a long value stays in view. Once it has focus, clicks place the caret and drag-select as usual.
/// </summary>
public static class SelectAllOnClick
{
    public static readonly DependencyProperty EnabledProperty = DependencyProperty.RegisterAttached(
        "Enabled", typeof(bool), typeof(SelectAllOnClick), new PropertyMetadata(false, OnChanged));

    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool v) => o.SetValue(EnabledProperty, v);

    static void OnChanged(DependencyObject o, DependencyPropertyChangedEventArgs e)
    {
        if (o is not TextBox t) return;
        t.PreviewMouseLeftButtonDown -= Down;
        t.GotKeyboardFocus -= Focused;
        if (e.NewValue is not true) return;
        t.PreviewMouseLeftButtonDown += Down;
        t.GotKeyboardFocus += Focused;
    }

    static void Down(object s, MouseButtonEventArgs e)
    {
        var t = (TextBox)s;
        if (t.IsKeyboardFocusWithin) return;
        // taking the click keeps the TextBox from moving the caret to the click point after focus selected everything
        e.Handled = true;
        t.Focus();
    }

    static void Focused(object s, KeyboardFocusChangedEventArgs e)
    {
        var t = (TextBox)s;
        t.SelectAll();
        // selecting puts the caret at the end, which scrolls a long value; show its start instead
        t.Dispatcher.BeginInvoke(t.ScrollToHome, System.Windows.Threading.DispatcherPriority.Loaded);
    }
}
