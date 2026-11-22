using System.Windows;
using System.Windows.Controls;
using WinForms = System.Windows.Forms;

namespace EDM.App.Windows;

/// <summary>The Tools tab: where ffmpeg, yt-dlp and deno come from, their versions, downloading them, and automatic updates.</summary>
public partial class SettingsWindow
{
    // ---- ffmpeg / yt-dlp / deno: the rules live in ManagedTool; this renders them and forwards clicks.
    sealed class ToolRow
    {
        public required ManagedTool Tool;
        public required Button Get;
        public required TextBlock Note, Ver;
        public required RadioButton RadPath, RadLocal, RadOwn;
        public required TextBox PathBox;
        public required Button Browse;
        public int Gen;
        public bool UpToDate;

        /// <summary>Takes the source from the radio buttons (the user clicked one).</summary>
        public void ReadSource() => Tool.Source = RadPath.IsChecked == true ? ToolSource.Path : RadLocal.IsChecked == true ? ToolSource.Local : RadOwn.IsChecked == true ? ToolSource.Own : ToolSource.None;

        /// <summary>Shows the tool's source in the radio buttons.</summary>
        public void ShowSource()
        {
            RadPath.IsChecked = Tool.Source == ToolSource.Path;
            RadLocal.IsChecked = Tool.Source == ToolSource.Local;
            RadOwn.IsChecked = Tool.Source == ToolSource.Own;
        }
    }

    ToolRow Ff => _ff ??= new ToolRow
    {
        Tool = _draft.Ffmpeg,
        Get = FfGet, Note = FfNote, Ver = FfVer, RadPath = FfRadPath, RadLocal = FfRadLocal, RadOwn = FfRadOwn, PathBox = FfPath, Browse = FfBrowse,
    };
    ToolRow Yt => _yt ??= new ToolRow
    {
        Tool = _draft.YtDlp,
        Get = YtGet, Note = YtNote, Ver = YtVer, RadPath = YtRadPath, RadLocal = YtRadLocal, RadOwn = YtRadOwn, PathBox = YtPath, Browse = YtBrowse,
    };
    ToolRow Dn => _dn ??= new ToolRow
    {
        Tool = _draft.Deno,
        Get = DnGet, Note = DnNote, Ver = DnVer, RadPath = DnRadPath, RadLocal = DnRadLocal, RadOwn = DnRadOwn, PathBox = DnPath, Browse = DnBrowse,
    };
    ToolRow? _ff, _yt, _dn;

    /// <summary>Refresh one row (or all of them when null): source choice, path, button label, and the current-vs-latest line.</summary>
    void UpdateTools(ToolRow? only = null, string? upToDateText = null)
    {
        foreach (var t in new[] { Ff, Yt, Dn })
        {
            if (only != null && only != t) continue;
            t.ReadSource();
            var onPath = t.Tool.OnPath;
            t.RadPath.IsEnabled = onPath != null;
            t.RadPath.ToolTip = onPath != null ? $"Use {t.Tool.Exe} from PATH" : $"{t.Tool.Exe} not found on PATH";
            t.Tool.FixSource(); t.ShowSource();
            t.Browse.IsEnabled = t.Tool.Source == ToolSource.Local;
            t.PathBox.Text = t.Tool.DisplayPath;
            SetToolNote(t.Note, "", false);
            t.Get.Content = t.Tool.Effective != null ? "Update" : "Download";
            t.Get.IsEnabled = GetAllowed(t);
            _ = ShowVersionAsync(t, upToDateText ?? "Up to date");
        }
        SyncAutoUpdate();
    }

    /// <summary>The Download/Update button is never usable for a local copy (the user manages it), nor while this window or the
    /// automatic update is installing, nor when already current.</summary>
    bool GetAllowed(ToolRow t) => !_toolBusy && ToolAutoUpdate.Installing == null && t.Tool.Source != ToolSource.Local && !t.UpToDate;

    readonly CancellationTokenSource _toolCts = new();
    /// <summary>Automatic updates not yet seen when this window opened; shown on the version lines, and marked seen once the Tools tab is opened.</summary>
    readonly Dictionary<string, DateTime> _autoUpdated = new(ToolUpdates.Current.PendingNotices);
    /// <summary>The setting is saved, and a first check started, by Save.</summary>
    void AutoUpdate_Click(object s, RoutedEventArgs e)
    {
        _autoUpdate.Click(AutoUpdateBox.IsChecked == true);
        SyncAutoUpdate();
    }

    void SyncAutoUpdate()
    {
        AutoUpdateBox.IsEnabled = _autoUpdate.Enabled;
        AutoUpdateBox.IsChecked = _autoUpdate.Checked;
        AutoUpdateBox.ToolTip = AutoUpdateBox.IsEnabled ? null : "Select \"Use EDM's own copy\" for a tool to keep it updated automatically.";
    }
    bool _toolBusy;

    /// <summary>"Current X version: A · Latest: B · Update available". Red when behind; the Update button is off when current.</summary>
    async Task ShowVersionAsync(ToolRow t, string upToDateText)
    {
        var mine = ++t.Gen;
        var path = t.Tool.Effective;
        t.Ver.SetResourceReference(TextBlock.ForegroundProperty, "FgFaintBrush");
        if (t.Tool.Source == ToolSource.Own && ToolAutoUpdate.Installing == t.Tool.Name) { t.Ver.Text = AutoProgressText; return; }
        t.Ver.Text = "Checking version…";
        ToolVersion v;
        try { v = await t.Tool.CheckAsync(_toolCts.Token); } catch (OperationCanceledException) { return; }
        if (t.Gen != mine) return;
        if (path == null)
        {
            t.UpToDate = false; t.Get.IsEnabled = GetAllowed(t);
            t.Ver.Text = t.Tool.MissingStatus;
            return;
        }
        var shown = v.Have ?? "unknown";
        if (v.Newest == null) { t.Ver.Text = $"Version: {shown}"; t.Get.IsEnabled = GetAllowed(t); return; }
        t.UpToDate = v.UpToDate;
        t.Get.IsEnabled = GetAllowed(t);
        if (t.UpToDate && upToDateText == "Up to date" && _autoUpdated.TryGetValue(t.Tool.Name, out var day)) upToDateText = ToolUpdates.Label(day);
        t.Ver.Text = $"Version: {shown}" + (v.Behind ? $" · Update available · Latest {v.Newest}" : t.UpToDate ? $" · {upToDateText}" : "");
        if (v.Behind) t.Ver.SetResourceReference(TextBlock.ForegroundProperty, "ErrBrush");
    }

    /// <summary>The automatic update started or finished: the buttons follow, and a finished update shows on its version line.</summary>
    void AutoInstallChanged()
    {
        if (ToolAutoUpdate.Installing == null)
        {
            foreach (var (name, day) in ToolUpdates.Current.PendingNotices) _autoUpdated[name] = day;
            if (PageTools.Visibility == Visibility.Visible) MarkAutoUpdatesSeen();
        }
        if (!_toolBusy) UpdateTools(); // while this window installs, its own finish refreshes the rows
    }

    static string AutoProgressText => ToolAutoUpdate.Paused ? $"Paused · {ToolAutoUpdate.Percent}%" : $"Updating automatically… {ToolAutoUpdate.Percent}%";

    void AutoProgressChanged() => Dispatcher.BeginInvoke(() =>
    {
        foreach (var t in new[] { Ff, Yt, Dn })
            if (t.Tool.Source == ToolSource.Own && ToolAutoUpdate.Installing == t.Tool.Name) { t.Gen++; t.Ver.Text = AutoProgressText; }
    });

    void MarkAutoUpdatesSeen()
    {
        if (_autoUpdated.Count == 0) return;
        foreach (var name in _autoUpdated.Keys) ToolUpdates.Current.PendingNotices.Remove(name);
        ToolUpdates.Current.Save();
    }

    void SetToolNote(TextBlock note, string text, bool error)
    {
        note.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrBrush" : "FgFaintBrush");
        note.Text = text; note.ToolTip = text.Length == 0 ? null : text;
        note.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    void GetYt_Click(object s, RoutedEventArgs e) => _ = GetToolAsync(Yt);
    void GetFfmpeg_Click(object s, RoutedEventArgs e) => _ = GetToolAsync(Ff);
    void GetDeno_Click(object s, RoutedEventArgs e) => _ = GetToolAsync(Dn);

    async Task GetToolAsync(ToolRow t)
    {
        if (_toolBusy) return;
        _toolBusy = true; Yt.Get.IsEnabled = Ff.Get.IsEnabled = Dn.Get.IsEnabled = false;
        t.ReadSource();
        // progress goes on the version line, so the page does not grow (and grow a scroll bar) while downloading
        void Show(string text) { t.Ver.SetResourceReference(TextBlock.ForegroundProperty, "FgFaintBrush"); t.Ver.Text = text; }
        t.Gen++; // a version check still in flight must not overwrite the progress
        SetToolNote(t.Note, "", false);
        var progress = new Progress<double>(f => Show($"Downloading {t.Tool.Name}… {f:P0}"));
        try
        {
            // GetAsync calls status after ConfigureAwait(false), i.e. on a pool thread; marshal to the UI thread.
            var r = await t.Tool.GetAsync(progress, msg => Dispatcher.Invoke(() => Show(msg)), _toolCts.Token);
            if (t.Tool.Source == ToolSource.Own) { _autoUpdate.ToolSetUp(); SyncAutoUpdate(); }
            t.ShowSource(); UpdateTools(t, r.AlreadyNewest ? null : "Updated successfully" + (r.SwitchedToOwn ? " · Press Save to use it" : ""));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            UpdateTools(t);
            t.Gen++; // the version check just started must not overwrite the error
            t.Ver.SetResourceReference(TextBlock.ForegroundProperty, "ErrBrush");
            t.Ver.Text = $"Could not download {t.Tool.Name}: {ex.Message}";
            t.Ver.ToolTip = t.Ver.Text;
        }
        finally { _toolBusy = false; Yt.Get.IsEnabled = GetAllowed(Yt); Ff.Get.IsEnabled = GetAllowed(Ff); Dn.Get.IsEnabled = GetAllowed(Dn); }
    }

    void BrowseYt_Click(object s, RoutedEventArgs e) => Locate(Yt);
    void BrowseFfmpeg_Click(object s, RoutedEventArgs e) => Locate(Ff);
    void BrowseDeno_Click(object s, RoutedEventArgs e) => Locate(Dn);

    /// <summary>File picker for a local copy; opens at the copy currently chosen so it is easy to pick a sibling or confirm it.</summary>
    void Locate(ToolRow t)
    {
        var cur = File.Exists(t.Tool.LocalPath.Trim()) ? t.Tool.LocalPath.Trim() : null;
        using var d = new WinForms.OpenFileDialog { Filter = $"{t.Tool.Exe}|{t.Tool.Exe}|Programs|*.exe", Title = $"Locate {t.Tool.Exe}" };
        if (cur != null) { d.InitialDirectory = Path.GetDirectoryName(cur); d.FileName = Path.GetFileName(cur); }
        if (d.ShowDialog() == WinForms.DialogResult.OK) { t.Tool.LocalPath = d.FileName; UpdateTools(t); }
    }
}
