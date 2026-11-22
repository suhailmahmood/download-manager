using System.Windows.Controls;
using WinForms = System.Windows.Forms;

namespace EDM.App.Controls;

/// <summary>The Windows folder picker behind the Browse buttons of folder boxes.</summary>
public static class FolderPicker
{
    /// <summary>Opens the picker at the folder in <paramref name="box"/>, titled <paramref name="title"/>; a picked folder replaces the box's text.</summary>
    public static void Into(TextBox box, string title)
    {
        using var d = new WinForms.FolderBrowserDialog { SelectedPath = box.Text, UseDescriptionForTitle = true, Description = title };
        if (d.ShowDialog() == WinForms.DialogResult.OK) box.Text = d.SelectedPath;
    }
}
