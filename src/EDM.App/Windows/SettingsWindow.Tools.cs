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
        /// <summary>What the last install from this window said ("Updated successfully..."), kept through later refreshes until the source changes.</summary>
        public string? Done;

        /// <summary>Takes the source from the radio buttons. Only when the user clicks one: everywhere else the tool's source is
        /// what the rows show, since an install can change it (a download for a local choice with no file switches to EDM's own copy).</summary>
        public void ReadSource() => Tool.Source = RadPath.IsChecked == true ? ToolSource.Path : RadLocal.IsChecked == true ? ToolSource.Local : ToolSource.Own;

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
            var onPath = t.Tool.OnPath;
            // the source cannot change while the tool is being installed: the install goes where the source pointed
            var installing = ToolAutoUpdate.IsInstalling(t.Tool.Name);
            t.RadPath.IsEnabled = onPath != null && !installing;
            t.RadLocal.IsEnabled = t.RadOwn.IsEnabled = !installing;
            t.RadPath.ToolTip = onPath != null ? $"Use {t.Tool.Exe} from PATH" : $"{t.Tool.Exe} not found on PATH";
            t.Tool.FixSource(); t.ShowSource();
            t.Browse.IsEnabled = t.Tool.Source == ToolSource.Local && !installing;
            t.PathBox.Text = t.Tool.DisplayPath;
            SetToolNote(t.Note, t.Tool.Source == ToolSource.Own && t.Tool.Effective == null && !installing
                ? "Downloads when you press Save, or now with Download" : "", false);
            t.Get.Content = t.Tool.Effective != null ? "Update" : "Download";
            t.Get.IsEnabled = GetAllowed(t);
            _ = ShowVersionAsync(t, upToDateText ?? t.Done ?? "Up to date");
        }
        SyncAutoUpdate();
    }

    /// <summary>The Download/Update button is never usable for a local copy (the user manages it), nor while that tool is being
    /// installed, nor when already current.</summary>
    bool GetAllowed(ToolRow t) => !ToolAutoUpdate.IsInstalling(t.Tool.Name) && t.Tool.Source != ToolSource.Local && !t.UpToDate;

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

    /// <summary>
    /// "Version: A · Update available · Latest B", or the progress of an install running now. Red when behind, when the last
    /// install failed (the reason is added), or for a local choice with no file; the Update button is off when current.
    /// </summary>
    async Task ShowVersionAsync(ToolRow t, string upToDateText)
    {
        var mine = ++t.Gen;
        var path = t.Tool.Effective;
        t.Ver.SetResourceReference(TextBlock.ForegroundProperty, "FgFaintBrush");
        t.Ver.ToolTip = null;
        if (ToolAutoUpdate.IsInstalling(t.Tool.Name)) { t.Ver.Text = ProgressText(t); return; }
        t.Ver.Text = "Checking version…";
        ToolVersion v;
        try { v = await t.Tool.CheckAsync(_toolCts.Token); } catch (OperationCanceledException) { return; }
        if (t.Gen != mine) return;
        var error = ToolAutoUpdate.ErrorOf(t.Tool.Name);
        string text;
        if (path == null)
        {
            t.UpToDate = false;
            text = error != null ? $"Could not download {t.Tool.Name}: {error}" : t.Tool.MissingStatus;
        }
        else
        {
            var shown = v.Have ?? "unknown";
            t.UpToDate = v.UpToDate;
            if (t.UpToDate && upToDateText == "Up to date" && _autoUpdated.TryGetValue(t.Tool.Name, out var day)) upToDateText = ToolUpdates.Label(day);
            text = $"Version: {shown}" + (v.Behind ? $" · Update available · Latest {v.Newest}" : t.UpToDate ? $" · {upToDateText}" : "");
            if (error != null && !t.UpToDate) text += $" · Could not update: {error}";
            else error = null; // an update that failed earlier no longer matters once current
        }
        t.Get.IsEnabled = GetAllowed(t);
        t.Ver.Text = text;
        if (error != null) t.Ver.ToolTip = text;
        var unsaved = path == null && t.Tool.Source == ToolSource.Local; // a local choice with no file is not saved
        if (v.Behind || error != null || unsaved) t.Ver.SetResourceReference(TextBlock.ForegroundProperty, "ErrBrush");
    }

    /// <summary>An install started or finished: the rows follow, and a finished update shows on its version line.</summary>
    void AutoInstallChanged()
    {
        foreach (var (name, day) in ToolUpdates.Current.PendingNotices) _autoUpdated[name] = day;
        if (PageTools.Visibility == Visibility.Visible) MarkAutoUpdatesSeen();
        UpdateTools();
    }

    static string ProgressText(ToolRow t)
    {
        var name = t.Tool.Name;
        var percent = ToolAutoUpdate.PercentOf(name);
        var missing = t.Tool.Effective == null;
        return ToolAutoUpdate.IsPaused(name) ? $"{(missing ? "Download" : "Update")} paused until downloads finish · {percent}%"
            : $"{(missing ? "Downloading" : "Updating")} {name}… {percent}%";
    }

    void AutoProgressChanged() => Dispatcher.BeginInvoke(() =>
    {
        foreach (var t in new[] { Ff, Yt, Dn })
            if (ToolAutoUpdate.IsInstalling(t.Tool.Name)) { t.Gen++; t.Ver.Text = ProgressText(t); }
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

    /// <summary>
    /// The install runs in <see cref="ToolAutoUpdate"/>, so closing this window does not stop it; its start and finish refresh the
    /// row (radios locked, progress and then any failure on the version line, as for a background install).
    /// </summary>
    async Task GetToolAsync(ToolRow t)
    {
        if (ToolAutoUpdate.IsInstalling(t.Tool.Name)) return;
        t.Done = null;
        // GetAsync reports status after ConfigureAwait(false), i.e. on a pool thread; the progress that follows replaces it
        var r = await ToolAutoUpdate.InstallAsync(t.Tool, msg => Dispatcher.BeginInvoke(() =>
        {
            if (ToolAutoUpdate.IsInstalling(t.Tool.Name)) { t.Gen++; t.Ver.Text = msg; }
        }));
        if (r == null || _toolCts.IsCancellationRequested) return; // failed (shown by the refresh), or this window has closed
        t.Done = r.AlreadyNewest ? null : "Updated successfully" + (r.SwitchedToOwn ? " · Press Save to use it" : "");
        UpdateTools(t);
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
