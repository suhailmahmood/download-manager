using System.Windows;
using System.Windows.Controls;

namespace EDM.App.Windows;

public partial class AddUrlWindow : Window
{
    readonly Intake _intake;
    readonly AppConfig _cfg;

    public AddUrlWindow(DownloadManager mgr, string? url)
    {
        InitializeComponent();
        _intake = new Intake(mgr);
        _cfg = mgr.Config;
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
        UrlBox.TextChanged += (_, _) => { PageBox.IsChecked = PageInfo.LooksLikeVideoPage(UrlBox.Text.Trim()); LoadQualities(); };
        PageBox.Checked += (_, _) => LoadQualities();
        PageBox.Unchecked += (_, _) => LoadQualities();
        LoadQualities();
        Loaded += (_, _) => { UrlBox.Focus(); UrlBox.SelectAll(); };
    }

    // ---- the quality box: the configured quality, then the rows of the page's quality menu, read as soon as
    // the link is a video page. The download that follows reuses that extraction (PageInfo keeps it).
    // While the page is read, and when reading it fails, a status inside the box says so.

    CancellationTokenSource? _menuCts;
    /// <summary>The page whose rows the box lists or is reading; null when the box holds the configured quality only.</summary>
    string? _menuUrl;

    async void LoadQualities()
    {
        var url = UrlBox.Text.Trim();
        var page = PageBox.IsChecked == true;
        QualityPanel.Visibility = page ? Visibility.Visible : Visibility.Collapsed;
        var want = page && Intake.IsHttp(url) ? url : null;
        if (want == _menuUrl && QualityBox.Items.Count > 0) return;
        _menuCts?.Cancel();
        _menuUrl = want;
        var q = _cfg.VideoQuality;
        QualityBox.Items.Clear();
        QualityBox.Items.Add(new ComboBoxItem { Content = "Default from Settings: " + SettingsDraft.QualityLabel(q) });
        QualityBox.SelectedIndex = 0;
        if (want == null) { ShowStatus(null); return; }
        ShowStatus("Loading video qualities...", spinning: true);
        using var cts = _menuCts = CancellationTokenSource.CreateLinkedTokenSource(_closeCts.Token);
        try
        {
            await Task.Delay(500, cts.Token); // typing or pasting: read the page the link settles on
            var (_, items) = await _intake.Pages.ChoicesAsync(new PageQuery(want, null, _cfg.VideoCodec), cts.Token);
            if (cts.IsCancellationRequested) return;
            foreach (var c in items) QualityBox.Items.Add(new ComboBoxItem { Content = c.Label, Tag = c.Id });
            ShowStatus(null);
        }
        catch (Exception ex) when (!cts.IsCancellationRequested)
        {
            ShowStatus("Could not read the video qualities", reason: ex.Message);
            if (_menuCts == cts) _menuUrl = null; // the same link entered again reads it again
        }
        catch (Exception) when (cts.IsCancellationRequested) { } // the link changed or the window closed
        finally { if (_menuCts == cts) _menuCts = null; }
    }

    /// <summary>The status inside the quality box (null hides it); <paramref name="reason"/> becomes the box's tooltip.</summary>
    void ShowStatus(string? text, bool spinning = false, string? reason = null)
    {
        QualityStatus.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
        QualityStatusText.Text = text ?? "";
        QualitySpinner.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
        QualityBox.ToolTip = reason;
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

        // the box decides: checked extracts the video from the page, unchecked downloads the link as a file.
        // A row of the quality box is a format of the page; the first one (no format) leaves the quality to the setting.
        var opts = new IntakeOptions
        {
            Start = start, Confirmed = true, AsPage = PageBox.IsChecked == true, OutputDir = dir, FileStem = NameBox.Text, Connections = AppConfig.Clamp(conns),
            FormatId = PageBox.IsChecked == true ? (QualityBox.SelectedItem as ComboBoxItem)?.Tag as string : null,
        };
        SetBusy(true);
        Err.SetResourceReference(TextBlock.ForegroundProperty, "FgDimBrush");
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
        Err.SetResourceReference(TextBlock.ForegroundProperty, "ErrBrush");
        Err.Text = message;
    }

    async void Download_Click(object s, RoutedEventArgs e) => await Submit(true);
    async void AddOnly_Click(object s, RoutedEventArgs e) => await Submit(false);
}
