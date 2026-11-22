using System.Windows;

namespace EDM.App.Windows;

public partial class AddUrlWindow : Window
{
    readonly Intake _intake;

    public AddUrlWindow(DownloadManager mgr, string? url)
    {
        InitializeComponent();
        _intake = new Intake(mgr);
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        if (url == null)
        {
            try { var t = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : ""; if (Intake.IsHttp(t)) url = t; } catch { }
        }
        UrlBox.Text = url ?? "";
        DirBox.Text = mgr.Config.DownloadDir;
        ConnBox.Text = mgr.Config.Connections.ToString();
        PageBox.IsChecked = PageInfo.LooksLikeVideoPage(UrlBox.Text);
        UrlBox.TextChanged += (_, _) => { PageBox.IsChecked = PageInfo.LooksLikeVideoPage(UrlBox.Text.Trim()); };
        Loaded += (_, _) => { UrlBox.Focus(); UrlBox.SelectAll(); };
    }

    void Browse_Click(object s, RoutedEventArgs e) => FolderPicker.Into(DirBox, "Save downloads to");

    // canceled when the window closes (X, Esc, Cancel): extraction stops and nothing gets added afterwards
    readonly CancellationTokenSource _closeCts = new();
    protected override void OnClosed(EventArgs e) { _closeCts.Cancel(); base.OnClosed(e); }

    /// <summary>Disable everything in the button row except Cancel, so a slow extraction can still be canceled.</summary>
    void SetBusy(bool busy)
    {
        foreach (UIElement c in Buttons.Children) if (c != CancelBtn) c.IsEnabled = !busy;
    }

    async Task<bool> Submit(bool start)
    {
        Err.Text = "";
        var url = UrlBox.Text.Trim();
        if (!Intake.IsHttp(url)) { Err.Text = "Enter a valid http(s) URL."; return false; }
        if (!int.TryParse(ConnBox.Text, out var conns) || conns < 1) { Err.Text = "Connections must be a number from 1 to " + AppConfig.MaxConnectionsLimit + "."; return false; }
        if (SettingsDraft.CheckTargetDir(DirBox.Text, out var dir) is { } dirErr) { Err.Text = dirErr; return false; }

        // the box decides: checked extracts the video from the page, unchecked downloads the link as a file
        var opts = new IntakeOptions
        {
            Start = start, Confirmed = true, AsPage = PageBox.IsChecked == true, OutputDir = dir, FileName = NameBox.Text, Connections = AppConfig.Clamp(conns),
        };
        SetBusy(true);
        Err.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "FgDimBrush");
        if (opts.AsPage == true) Err.Text = "Extracting video from the page ...";
        IntakeResult res;
        try { res = await _intake.AddAsync(new[] { url }, opts, _closeCts.Token); }
        catch (OperationCanceledException) { return false; } // the window was closed: nothing is added
        catch (Exception ex) { ShowError(ex.Message); return false; }
        if (res.Failures.Count == 0) { Close(); return true; }
        ShowError(res.Failures[0].Reason);
        return false;
    }

    /// <summary>The add failed: the message in red, and the buttons usable again.</summary>
    void ShowError(string message)
    {
        SetBusy(false);
        Err.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "ErrBrush");
        Err.Text = message;
    }

    async void Download_Click(object s, RoutedEventArgs e) => await Submit(true);
    async void AddOnly_Click(object s, RoutedEventArgs e) => await Submit(false);
}
