using System.Windows;

namespace EDM.App.Windows;

/// <summary>Themed replacement for MessageBox: a heading, some text and one or two buttons.</summary>
public partial class DialogWindow : Window
{
    DialogWindow(string title, string message, string yes, string? no)
    {
        InitializeComponent();
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        Head.Text = title;
        Body.Text = message;
        YesBtn.Content = yes;
        if (no == null) { NoBtn.Visibility = Visibility.Collapsed; YesBtn.IsCancel = true; }
        else NoBtn.Content = no;
    }

    bool _mid;

    /// <summary>Centered on <paramref name="owner"/> while it is loaded, else on the screen.</summary>
    void Place(Window? owner)
    {
        if (owner != null && owner.IsLoaded) Owner = owner; else WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    void Yes_Click(object s, RoutedEventArgs e) { DialogResult = true; }
    void No_Click(object s, RoutedEventArgs e) { DialogResult = false; }
    void Mid_Click(object s, RoutedEventArgs e) { _mid = true; DialogResult = true; }

    /// <summary>Remove prompt: list only, list and file, or cancel. <paramref name="remember"/> is the "don't ask again" box.</summary>
    public static DeleteAction AskRemove(Window? owner, int count, out bool remember)
    {
        var w = new DialogWindow(count == 1 ? "Remove download?" : $"Remove {count} downloads?",
            "Remove from the list only, or delete the downloaded file too.", "Delete file too", "Cancel");
        w.MidBtn.Content = "Remove from list";
        w.MidBtn.Visibility = Visibility.Visible;
        // Enter must not delete files: the safe "Remove from list" is the default, the destructive one is a plain button
        w.YesBtn.IsDefault = false; w.YesBtn.ClearValue(StyleProperty);
        w.MidBtn.IsDefault = true; w.MidBtn.SetResourceReference(StyleProperty, "PrimaryButton");
        w.RememberBox.Content = "Don't ask again (change in Settings)";
        w.RememberBox.Visibility = Visibility.Visible;
        w.Place(owner);
        var ok = w.ShowDialog() == true;
        remember = ok && w.RememberBox.IsChecked == true;
        return !ok ? DeleteAction.Ask : w._mid ? DeleteAction.ListOnly : DeleteAction.WithFile;
    }

    /// <summary>Modal question. True when the primary button is pressed; closing or Esc counts as the second button.</summary>
    public static bool Ask(Window? owner, string title, string message, string yes = "Yes", string no = "No")
    {
        var w = new DialogWindow(title, message, yes, no);
        w.Place(owner);
        return w.ShowDialog() == true;
    }

    /// <summary>Like <see cref="Ask"/>, with a body made of runs of plain and bold text.</summary>
    public static bool AskRuns(Window? owner, string title, IEnumerable<(string Text, bool Bold)> body, string yes, string no)
    {
        var w = new DialogWindow(title, "", yes, no);
        foreach (var (text, bold) in body)
            w.Body.Inlines.Add(bold ? new System.Windows.Documents.Run(text) { FontWeight = FontWeights.SemiBold } : new System.Windows.Documents.Run(text));
        w.Place(owner);
        return w.ShowDialog() == true;
    }

    /// <summary>Modal notice with a single OK button.</summary>
    public static void Info(Window? owner, string title, string message, string ok = "OK")
    {
        var w = new DialogWindow(title, message, ok, null);
        w.Place(owner);
        w.ShowDialog();
    }
}
