using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace EDM.App.Controls;

/// <summary>A row of segment buttons (the SegmentButton style) of which exactly one is checked: a pick-one choice built in code.</summary>
public static class SegmentButtons
{
    /// <summary>
    /// Fills <paramref name="host"/> with one button per item, its key as the Tag; the one <paramref name="get"/> names is checked.
    /// A click passes the button's key to <paramref name="set"/>, checks the button <paramref name="get"/> then names, and calls
    /// <paramref name="after"/>.
    /// </summary>
    public static void Fill<T>(Panel host, IEnumerable<(T Key, string Label)> items, Func<T> get, Action<T> set, Action? after = null)
    {
        var style = (Style)host.FindResource("SegmentButton");
        foreach (var (key, label) in items)
        {
            var b = new ToggleButton { Content = label, Tag = key, Style = style, IsChecked = EqualityComparer<T>.Default.Equals(key, get()) };
            b.Click += (_, _) =>
            {
                set(key);
                foreach (ToggleButton o in host.Children) o.IsChecked = EqualityComparer<T>.Default.Equals((T)o.Tag, get());
                after?.Invoke();
            };
            host.Children.Add(b);
        }
    }
}
