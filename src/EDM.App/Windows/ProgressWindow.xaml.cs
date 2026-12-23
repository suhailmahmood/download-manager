using System.Windows;
using System.Windows.Threading;

namespace EDM.App.Windows;

public partial class ProgressWindow : Window
{
    readonly DownloadManager _mgr;
    readonly DownloadJob _job;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    bool _sawActive;

    public ProgressWindow(DownloadManager mgr, DownloadJob job)
    {
        InitializeComponent();
        _mgr = mgr; _job = job;
        // set here, not by the first refresh: a small file can finish before the window loads, and must still close it
        _sawActive = job.State != JobState.Completed;
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        UrlText.Text = job.Url;
        var source = ShellOpen.SourcePage(job);
        SourceText.Text = source;
        SourceText.ToolTip = source;
        SourceLabel.Visibility = SourceText.Visibility = source != null ? Visibility.Visible : Visibility.Collapsed;
        if (UiSettings.Current.ProgressDetailsOpen) SetDetails(true);
        LimitBox.Text = job.SpeedLimitKBps.ToString();
        ConnBox.Text = ConnCount().ToString();
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) => { Refresh(); _timer.Start(); };
        Closed += (_, _) => _timer.Stop();
    }

    int ConnCount() => _job.Request.Connections > 0 ? _job.Request.Connections : _mgr.Config.Connections;

    void Refresh()
    {
        var j = _job;
        // removed, deleted or downloaded again from the main list: this job is no longer the manager's, so there is nothing to show
        if (!ReferenceEquals(_mgr.Find(j.Id), j)) { _timer.Stop(); Close(); return; }
        var v = ProgressView.Of(j, ConnCount());
        NameText.Text = v.Name;
        Title = v.Title;
        PctText.Text = v.Percent;
        StatusText.Text = v.Status;
        DoneText.Text = v.Done;
        SpeedText.Text = v.Speed;
        EtaLabel.Text = v.EtaLabel;
        EtaText.Text = v.Eta;
        ConnText.Text = v.Connections;
        Taskbar.ProgressState = j.State switch
        {
            JobState.Failed => System.Windows.Shell.TaskbarItemProgressState.Error,
            JobState.Paused => System.Windows.Shell.TaskbarItemProgressState.Paused,
            JobState.Downloading or JobState.Finalizing => j.Fraction >= 0
                ? System.Windows.Shell.TaskbarItemProgressState.Normal : System.Windows.Shell.TaskbarItemProgressState.Indeterminate,
            JobState.Queued or JobState.Probing => System.Windows.Shell.TaskbarItemProgressState.Indeterminate,
            _ => System.Windows.Shell.TaskbarItemProgressState.None,
        };
        Taskbar.ProgressValue = Math.Clamp(v.Fraction, 0, 1);
        PathText.Text = j.FilePath ?? "";
        PathText.ToolTip = j.FilePath;
        var map = j.SegmentMap();
        Map.Set(map.Segments, map.Total, v.Fraction);
        ErrText.Text = j.State == JobState.Failed ? j.Error ?? "" : "";
        ErrText.Visibility = ErrText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        bool done = j.State == JobState.Completed;
        if (done && _sawActive) { _timer.Stop(); Close(); return; } // finished while watching: the completion window takes over
        if (!done) _sawActive = true;
        CancelBtn.Visibility = done ? Visibility.Collapsed : Visibility.Visible;
        OpenBtn.Visibility = FolderBtn.Visibility = done ? Visibility.Visible : Visibility.Collapsed;
        PauseBtn.Visibility = done ? Visibility.Collapsed : Visibility.Visible;
        PauseBtn.Content = j.State.CanResume() ? (j.State == JobState.Failed ? "Retry" : "Resume") : "Pause";
        PauseBtn.IsEnabled = j.State.CanPause() || j.State.CanResume();
        CloseBtn.Content = done ? "Close" : "Hide";
    }

    void Details_Click(object s, RoutedEventArgs e)
    {
        bool open = DetailsPanel.Visibility != Visibility.Visible;
        SetDetails(open);
        UiSettings.Current.ProgressDetailsOpen = open;
        UiSettings.Current.SaveOrReport(this);
    }

    void SetDetails(bool open)
    {
        DetailsPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        // collapsed: the toggle sits in the button row; expanded: above the details
        var from = open ? DetailsFooterHost : DetailsTopHost;
        var to = open ? DetailsTopHost : DetailsFooterHost;
        from.Child = null; to.Child = DetailsBtn;
        DetailsTopHost.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        DetailsChevron.Text = open ? "" : "";
    }

    void Pause_Click(object s, RoutedEventArgs e)
    {
        if (_job.State.CanResume()) ResumeFlow.Resume(_mgr, _job, this); else _mgr.Pause(_job);
    }

    void ApplyLimit_Click(object s, RoutedEventArgs e)
    {
        if (int.TryParse(LimitBox.Text.Trim(), out var n) && n >= 0) { _job.SpeedLimitKBps = n; _mgr.Save(); }
        else LimitBox.Text = _job.SpeedLimitKBps.ToString();
    }

    void ApplyConn_Click(object s, RoutedEventArgs e)
    {
        if (int.TryParse(ConnBox.Text.Trim(), out var n) && n >= 1) { _mgr.SetConnections(_job, n); ConnBox.Text = AppConfig.Clamp(n).ToString(); }
        else ConnBox.Text = ConnCount().ToString();
    }

    async void Cancel_Click(object s, RoutedEventArgs e)
    {
        if (!DialogWindow.Ask(this, "Cancel the download?", "This removes the download and deletes what was downloaded so far.", "Cancel download", "Keep")) return;
        _timer.Stop();
        var removing = _mgr.RemoveAsync(_job.Id, true);
        Close();
        try { await removing; }
        catch (Exception ex) { DialogWindow.Info(null, "Could not cancel the download", ex.Message); }
    }

    void Open_Click(object s, RoutedEventArgs e)
    {
        if (_job.FilePath is { } p && File.Exists(p)) ShellOpen.OpenFile(p);
    }

    void Folder_Click(object s, RoutedEventArgs e) => ShellOpen.ShowInFolder(_job.FilePath);

    void Source_Click(object s, RoutedEventArgs e) => ShellOpen.OpenUrl(SourceText.Text);

    void Close_Click(object s, RoutedEventArgs e) => Close();
}
