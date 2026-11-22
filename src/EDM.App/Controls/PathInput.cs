using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace EDM.App.Controls;

/// <summary>What a TextBox with <see cref="PathInput"/> holds.</summary>
public enum PathKind { None, Folder, FileName }

/// <summary>
/// Attached behavior for every TextBox that takes a path: <c>app:PathInput.Kind="Folder"</c> (a folder path) or
/// <c>app:PathInput.Kind="FileName"</c> (a bare file name). Characters Windows does not allow there are refused when typed,
/// and removed from pasted or dropped text. In a folder a colon is allowed only as the drive colon (C:).
/// </summary>
public static class PathInput
{
    public static readonly DependencyProperty KindProperty =
        DependencyProperty.RegisterAttached("Kind", typeof(PathKind), typeof(PathInput), new PropertyMetadata(PathKind.None, OnChanged));

    public static PathKind GetKind(DependencyObject d) => (PathKind)d.GetValue(KindProperty);
    public static void SetKind(DependencyObject d, PathKind v) => d.SetValue(KindProperty, v);

    static readonly char[] FolderBad = Path.GetInvalidPathChars().Concat(new[] { '*', '?', '<', '>', '|', '"' }).Distinct().ToArray();
    static readonly char[] NameBad = Path.GetInvalidFileNameChars();

    static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBox t) return;
        t.PreviewTextInput -= Input;
        t.TextChanged -= Changed;
        DataObject.RemovePastingHandler(t, Paste);
        if ((PathKind)e.NewValue == PathKind.None) return;
        t.PreviewTextInput += Input;
        t.TextChanged += Changed;
        DataObject.AddPastingHandler(t, Paste);
        Fix(t);
    }

    /// <summary><paramref name="text"/> without the characters a path of this kind does not allow, for text that goes in at position <paramref name="at"/>.</summary>
    static string Clean(PathKind kind, string text, int at = 0)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var ok = kind switch
            {
                PathKind.Folder => c == ':' ? at + sb.Length == 1 : Array.IndexOf(FolderBad, c) < 0,
                PathKind.FileName => Array.IndexOf(NameBad, c) < 0,
                _ => true,
            };
            if (ok) sb.Append(c);
        }
        return sb.ToString();
    }

    static void Input(object s, TextCompositionEventArgs e)
    {
        var t = (TextBox)s;
        if (Clean(GetKind(t), e.Text, t.SelectionStart) != e.Text) e.Handled = true;
    }

    static void Paste(object s, DataObjectPastingEventArgs e)
    {
        if (e.DataObject.GetData(DataFormats.UnicodeText) is not string text) return;
        var t = (TextBox)s;
        var clean = Clean(GetKind(t), text.Trim(), t.SelectionStart);
        if (clean == text) return;
        e.CancelCommand();
        t.SelectedText = clean;
        t.Select(t.SelectionStart + clean.Length, 0);
    }

    // catches what bypasses typing and paste (drag and drop, IME, text set from code)
    static void Changed(object s, TextChangedEventArgs e) => Fix((TextBox)s);

    static void Fix(TextBox t)
    {
        var clean = Clean(GetKind(t), t.Text);
        if (clean == t.Text) return;
        var caret = Math.Clamp(t.CaretIndex - (t.Text.Length - clean.Length), 0, clean.Length);
        t.Text = clean;
        t.CaretIndex = caret;
    }
}
