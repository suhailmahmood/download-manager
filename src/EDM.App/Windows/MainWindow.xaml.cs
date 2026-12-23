using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace EDM.App.Windows;

public partial class MainWindow : Window
{
    readonly DownloadManager _mgr;
    readonly ObservableCollection<DownloadItem> _items = new();
    readonly Dictionary<string, DownloadItem> _byId = new();
    readonly ListCollectionView _view;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    // a few seconds after the window goes to the tray, memory the hidden UI does not need is given back (MemoryTrim)
    readonly DispatcherTimer _trim = new() { Interval = TimeSpan.FromSeconds(3) };
    readonly Queue<double> _speeds = new();
    DateTime _lastSample;
    long _toolBytes;
    /// <summary>Filter, batch, search and sort, and the rules that follow from them; this window only renders it.</summary>
    readonly DownloadList _list = new() { Sort = UiSettings.Current.Sort };
    string? _clipUrl, _lastClip;

    readonly IAppShell _shell;

    public MainWindow(DownloadManager mgr, IAppShell shell)
    {
        InitializeComponent();
        _mgr = mgr; _shell = shell;
        Icon = AppIcon.Window;
        Width = UiSettings.Current.Width; Height = UiSettings.Current.Height;
        _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_items);
        _view.Filter = o => _list.Matches((DownloadItem)o);
        List.ItemsSource = _view;
        ThemeService.Register(this);
        _timer.Tick += (_, _) => Tick();
        // nothing reads the list while the window is hidden in the tray: refresh it only while it is shown
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { _trim.Stop(); Tick(); _timer.Start(); ProbeFiles(_items.ToList()); }
            else { _timer.Stop(); _trim.Start(); }
        };
        _trim.Tick += (_, _) => { _trim.Stop(); if (!IsVisible) MemoryTrim.Now(); };
        // a file may have been moved or deleted while the user was in another window
        Activated += (_, _) => { CheckClipboard(); ProbeFiles(_items.ToList()); };
        // only the normal size is kept: a maximized window would come back as a screen-sized normal one
        SizeChanged += (_, _) => { if (WindowState != WindowState.Normal) return; UiSettings.Current.Width = ActualWidth; UiSettings.Current.Height = ActualHeight; };
        Closing += OnClosing;
        foreach (var a in Enum.GetValues<AfterDoneAction>()) AfterBox.Items.Add(new ComboBoxItem { Content = a.Label(), Tag = a });
        AfterBox.SelectedIndex = 0;
        foreach (var (key, label) in DownloadList.SortChoices) SortBox.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        SortBox.SelectedIndex = Math.Max(0, Array.FindIndex(DownloadList.SortChoices, c => c.Key == UiSettings.Current.Sort));
    }

    void Sort_Changed(object s, SelectionChangedEventArgs e)
    {
        if (SortBox.SelectedItem is not ComboBoxItem { Tag: string key }) return;
        UiSettings.Current.Sort = _list.Sort = key;
        ApplySort();
    }

    /// <summary>Setting the comparer re-sorts and re-filters the view.</summary>
    void ApplySort() => _view.CustomSort = _list.Order;

    string _batchKeys = "";
    /// <summary>The picker labels need recounting: a download came, went or changed state, or the picker must be rebuilt.</summary>
    bool _batchDirty = true;
    (int, BatchEntry?, string?) _batchSig;

    void Batch_Click(object s, RoutedEventArgs e)
    {
        var w = new BatchWindow(_mgr) { Owner = this };
        w.ShowDialog();
        if (w.AddedBatchId == null) return;
        Tick();
        _list.BatchId = w.AddedBatchId; // show the new batch on its own
        SyncBatchBox();
        _view.Refresh();
    }

    void Batch_Changed(object s, SelectionChangedEventArgs e)
    {
        if (BatchBox.SelectedItem is not ComboBoxItem it) return;
        if (it.Tag as string == ClearTag)
        {
            // arrowing through the closed box lands here too: never wipe the history without asking
            if (DialogWindow.Ask(this, "Clear batch history?", "This removes the list of batches. Downloads stay as they are.", "Clear", "Cancel"))
                { BatchHistory.Clear(); _list.BatchId = null; }
            _batchKeys = ""; _batchDirty = true; SyncBatchBox(); return;
        }
        _list.BatchId = it.Tag as string;
        _batchKeys = ""; _batchDirty = true;
        SyncBatchBox();
    }

    /// <summary>The batch picker lists every batch ever started (batches.json), newest first, and stays while any exists.</summary>
    /// <returns>True when the picker was rebuilt (the list view is then refreshed too).</returns>
    bool SyncBatchBox()
    {
        // batches are only added at the end of the history (or all cleared): its count and last entry tell when it changed
        var rec = BatchHistory.All;
        var sig = (rec.Count, rec.Count > 0 ? rec[^1] : null, _list.BatchId);
        if (!_batchDirty && sig == _batchSig) return false;
        _batchDirty = false; _batchSig = sig;
        var choices = _list.Batches(_items.Select(i => i.Job).ToList(), rec);
        var keys = string.Join("|", choices.Select(c => c.Label)) + "/" + _list.BatchId;
        if (keys == _batchKeys) return false;
        _batchKeys = keys;
        BatchBox.SelectionChanged -= Batch_Changed;
        BatchBox.Items.Clear();
        foreach (var c in choices) BatchBox.Items.Add(new ComboBoxItem { Content = c.Label, Tag = c.Id });
        bool picker = DownloadList.ShowsBatchPicker(rec);
        if (picker)
        {
            var clear = new ComboBoxItem { Content = "Clear batch history", Tag = ClearTag };
            clear.SetResourceReference(ForegroundProperty, "FgDimBrush");
            BatchBox.Items.Add(clear);
        }
        BatchBox.SelectedIndex = Math.Max(0, choices.ToList().FindIndex(c => c.Id == _list.BatchId));
        BatchBox.SelectionChanged += Batch_Changed;
        // the picker takes the place of the "All" button for as long as a batch is on record
        BatchBox.Visibility = picker ? Visibility.Visible : Visibility.Collapsed;
        FAll.Visibility = picker ? Visibility.Collapsed : Visibility.Visible;
        _view.Refresh();
        return true;
    }

    const string ClearTag = "{clear}";

    void After_Changed(object s, SelectionChangedEventArgs e)
    {
        if (AfterBox.SelectedItem is ComboBoxItem { Tag: AfterDoneAction a }) _shell.AfterDone = a;
    }

    /// <summary>The "when all done" action fired: put the box back to "Do nothing".</summary>
    public void AfterReset() => AfterBox.SelectedIndex = 0;

    // ------------------------------------------------------------ list sync
    void Tick()
    {
        // the list follows the manager's jobs: add the new ones, drop the ones that are gone
        var jobs = _mgr.Jobs;
        bool changed = false;
        foreach (var j in jobs)
        {
            if (_byId.ContainsKey(j.Id)) continue;
            var it = new DownloadItem(j);
            _byId[j.Id] = it; _items.Add(it);
            changed = true;
        }
        if (_byId.Count > jobs.Count)
        {
            var ids = jobs.Select(j => j.Id).ToHashSet();
            for (int k = _items.Count - 1; k >= 0; k--)
                if (!ids.Contains(_items[k].Job.Id)) { _byId.Remove(_items[k].Job.Id); _items.RemoveAt(k); }
            changed = true;
        }

        List<DownloadItem>? probe = null;
        foreach (var i in _items)
        {
            if (i.Update()) changed = true;
            if (i.NeedsProbe) (probe ??= new()).Add(i);
        }
        if (probe != null) ProbeFiles(probe);
        var counts = _list.Count(_items.Select(i => i.Job));
        if (changed) _batchDirty = true;
        // a download came, went or changed state: re-filter and re-sort (unless the batch picker just did)
        if (!SyncBatchBox() && changed) _view.Refresh();

        FAll.Content = $"All  {counts.All}";
        FActive.Content = $"Active  {counts.Active}";
        FDone.Content = $"Completed  {counts.Done}";
        FStopped.Content = $"Paused / failed  {counts.Stopped}";

        var empty = _view.IsEmpty;
        Empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty) (EmptyTitle.Text, EmptyHint.Text) = DownloadList.EmptyText(_items.Count > 0);

        StatusText.Text = DownloadList.Status(counts, _mgr.Config);
        // one sample a second, so the 60 samples span the minute the graph's tooltip promises; a tool download
        // (ffmpeg, yt-dlp, deno) counts too, at its average speed since the last sample
        var now = DateTime.UtcNow;
        if (now - _lastSample >= TimeSpan.FromSeconds(1))
        {
            var toolBytes = ToolInstaller.Received;
            var toolSpeed = (toolBytes - _toolBytes) / (now - _lastSample).TotalSeconds;
            _lastSample = now;
            _toolBytes = toolBytes;
            _speeds.Enqueue(counts.Speed + toolSpeed);
            while (_speeds.Count > 60) _speeds.Dequeue();
            DrawSpark();
        }
    }

    void DrawSpark()
    {
        const double w = 160, h = 26;
        bool any = _speeds.Any(v => v > 0);
        SparkBox.Visibility = any ? Visibility.Visible : Visibility.Collapsed; // nothing to graph while idle
        if (!any) return;
        var max = Math.Max(_speeds.Max(), 1024 * 1024);
        var pts = new PointCollection();
        int n = _speeds.Count, idx = 0;
        foreach (var s in _speeds)
        {
            double x = n <= 1 ? 0 : w * (60 - n + idx) / 59.0;
            pts.Add(new Point(x, h - 2 - (h - 4) * s / max));
            idx++;
        }
        Spark.Points = pts;
        var fill = new PointCollection(pts) { new Point(pts[^1].X, h), new Point(pts[0].X, h) };
        SparkFill.Points = fill;
    }

    // ------------------------------------------------------------ toolbar
    void Add_Click(object s, RoutedEventArgs e) => ShowAdd(null);

    public void ShowAdd(string? url)
    {
        if (Reuse<AddUrlWindow>()) return;
        ShowOwned(new AddUrlWindow(_mgr, url));
    }

    /// <summary>
    /// Shows a dialog owned by this window while it is on screen. With the window hidden in the tray the dialog stands alone:
    /// centered on the screen under the mouse, with its own taskbar button, so the tray menu need not bring the main window up.
    /// </summary>
    void ShowOwned(Window w)
    {
        if (IsVisible)
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal; // an owned window hides with a minimized owner
            w.Owner = this;
        }
        else { w.WindowStartupLocation = WindowStartupLocation.CenterScreen; w.ShowInTaskbar = true; }
        w.ShowDialog();
    }

    /// <summary>Brings an open dialog of this type to the front instead of opening a second one; true when there was one.</summary>
    static bool Reuse<T>() where T : Window
    {
        if (Application.Current.Windows.OfType<T>().FirstOrDefault(w => w.IsVisible) is not { } open) return false;
        if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
        open.Activate();
        return true;
    }

    /// <summary>The list's filter, batch and search; the tray menu acts on its picked batch too.</summary>
    public DownloadList ListModel => _list;

    List<DownloadJob> Visible() => _list.Shown(_items);

    void PauseAll_Click(object s, RoutedEventArgs e) => _mgr.PauseAll(Visible());
    void ResumeAll_Click(object s, RoutedEventArgs e) => _mgr.ResumeAll(Visible());
    void Clear_Click(object s, RoutedEventArgs e)
    {
        var shown = Visible().ToHashSet();
        _mgr.ClearFinished(shown.Contains);
        Tick();
    }
    void Settings_Click(object s, RoutedEventArgs e) => ShowSettings();
    public void ShowSettings()
    {
        if (Reuse<SettingsWindow>()) return;
        ShowOwned(new SettingsWindow(_mgr));
    }

    void Search_Changed(object s, TextChangedEventArgs e)
    {
        _list.Query = SearchBox.Text; _view.Refresh();
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    static ListFilter FilterOf(object button) => Enum.Parse<ListFilter>((string)((FrameworkElement)button).Tag, ignoreCase: true);

    void Filter_Click(object s, RoutedEventArgs e)
    {
        _list.Filter = _list.Pick(FilterOf(s), FAll.Visibility != Visibility.Visible);
        foreach (var b in new[] { FAll, FActive, FDone, FStopped }) b.IsChecked = FilterOf(b) == _list.Filter;
        ApplySort();
    }

    // ------------------------------------------------------------ per-item actions
    DownloadItem? Item(object s) => (s as FrameworkElement)?.DataContext as DownloadItem;
    IEnumerable<DownloadItem> Targets(object s)
    {
        if (s is MenuItem) return List.SelectedItems.Cast<DownloadItem>().ToList();
        return Item(s) is { } i ? new[] { i } : Array.Empty<DownloadItem>();
    }

    void ItemPause_Click(object s, RoutedEventArgs e) { foreach (var i in Targets(s)) if (i.CanPause) _mgr.Pause(i.Job); }
    void ItemResume_Click(object s, RoutedEventArgs e) { foreach (var i in Targets(s)) if (i.CanResume) ResumeFlow.Resume(_mgr, i.Job, this); }
    void ItemOpen_Click(object s, RoutedEventArgs e) { foreach (var i in Targets(s)) Open(i); }
    void ItemFolder_Click(object s, RoutedEventArgs e) { foreach (var i in Targets(s)) Folder(i); }
    void ItemRemove_Click(object s, RoutedEventArgs e) => Run("Could not remove", RemoveAsync(Targets(s).ToList(), false));
    void MenuDelete_Click(object s, RoutedEventArgs e)
    {
        var sel = Targets(s).ToList();
        if (sel.Count == 0) return;
        if (!DialogWindow.Ask(this, "Delete from disk?", sel.Count == 1 ? "This removes the download and its file from disk." : $"This removes {sel.Count} downloads and their files from disk.", "Delete", "Cancel")) return;
        Run("Could not delete", RemoveAsync(sel, true));
    }

    /// <summary>Removes each download (and its file when asked), then refreshes the list, also after a failure.</summary>
    async Task RemoveAsync(List<DownloadItem> sel, bool deleteFiles)
    {
        try { foreach (var i in sel) await _mgr.RemoveAsync(i.Job.Id, deleteFiles); }
        finally { Tick(); }
    }

    /// <summary>Lets a click handler start async work: a failure is shown in a dialog instead of being lost or crashing the app.</summary>
    async void Run(string title, Task work)
    {
        try { await work; }
        catch (Exception ex) { DialogWindow.Info(IsVisible ? this : null, title, ex.Message); }
    }
    void MenuCopy_Click(object s, RoutedEventArgs e)
    {
        var u = string.Join("\n", Targets(s).Select(i => i.Job.Url));
        if (u.Length > 0 && !ClipboardText.TrySet(u)) DialogWindow.Info(this, "Could not copy the link", "Another app is using the clipboard. Try again in a moment.");
    }

    void MenuRedo_Click(object s, RoutedEventArgs e)
    {
        var sel = Targets(s).ToList();
        if (sel.Count == 0) return;
        if (!DialogWindow.Ask(this, "Download again from scratch?", sel.Count == 1 ? "This deletes the downloaded file and downloads it again." : $"This deletes the files of {sel.Count} downloads and downloads them again.", "Download again", "Cancel")) return;
        Run("Could not download again", RedoAsync(sel));
    }

    /// <summary>Deletes each download and its file, then adds it again as a new job under the same name.</summary>
    async Task RedoAsync(List<DownloadItem> sel)
    {
        foreach (var i in sel)
        {
            // a new request: the removed job keeps its own
            var rq = i.Job.Request.Copy();
            await _mgr.RemoveAsync(i.Job.Id, true);
            rq.FileName = i.Job.FilePath != null ? Path.GetFileName(i.Job.FilePath) : rq.FileName;
            _mgr.Add(rq, confirmed: true);
        }
    }

    bool _probing;

    /// <summary>
    /// Looks on disk whether each item's file and folder exist, off the UI thread (a network drive can stall), and
    /// enables the open buttons from the result. Runs when the window is shown or activated and for items whose path changed.
    /// </summary>
    async void ProbeFiles(List<DownloadItem> items)
    {
        if (_probing || items.Count == 0) return;
        _probing = true;
        try
        {
            var found = await Task.Run(() => items.Select(i => (Item: i, Result: i.Probe())).ToList());
            foreach (var (i, r) in found) i.ApplyProbe(r);
        }
        catch { }
        finally { _probing = false; }
    }

    /// <summary>The menu opens only for a row, never for the empty space around rows, and always acts on the row it was opened on.</summary>
    void List_ContextMenuOpening(object s, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject d || ItemsControl.ContainerFromElement(List, d) is not ListBoxItem row) { e.Handled = true; return; }
        // Ctrl or Shift + right click does not select the row by itself
        if (!row.IsSelected) List.SelectedItem = row.DataContext;
    }

    void Menu_Opened(object s, RoutedEventArgs e)
    {
        var sel = List.SelectedItems.Cast<DownloadItem>().ToList();
        MOpen.IsEnabled = sel.Any(i => i.CanOpen);
        MPause.Visibility = sel.Any(i => i.CanPause) ? Visibility.Visible : Visibility.Collapsed;
        MResume.Visibility = sel.Any(i => i.CanResume) ? Visibility.Visible : Visibility.Collapsed;
    }

    void ItemX_Click(object s, RoutedEventArgs e) => Run("Could not remove", DeleteAsync(Targets(s).ToList()));

    Task DeleteSelectedAsync() => DeleteAsync(List.SelectedItems.Cast<DownloadItem>().ToList());

    /// <summary>The Delete key and the X icon: what happens follows the "delete action" setting.</summary>
    async Task DeleteAsync(List<DownloadItem> sel)
    {
        if (sel.Count == 0) return;
        var act = UiSettings.Current.DeleteAction;
        if (act == DeleteAction.Ask)
        {
            act = DialogWindow.AskRemove(this, sel.Count, out var remember);
            if (act == DeleteAction.Ask) return;
            if (remember) { UiSettings.Current.DeleteAction = act; UiSettings.Current.SaveOrReport(this); }
        }
        await RemoveAsync(sel, act == DeleteAction.WithFile);
    }

    /// <summary>The Details menu entry and a double click on the list.</summary>
    void ItemDetails_Click(object s, RoutedEventArgs e)
    {
        if (List.SelectedItem is DownloadItem i) _shell.ShowProgress(i.Job);
    }

    void List_KeyDown(object s, KeyEventArgs e)
    {
        if (e.Key == Key.Delete) { Run("Could not remove", DeleteSelectedAsync()); e.Handled = true; }
        else if (e.Key == Key.Enter && List.SelectedItem is DownloadItem i && i.CanOpen) Open(i);
        else if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control) List.SelectAll();
    }

    static void Open(DownloadItem i)
    {
        if (i.IsDone && i.Job.FilePath is { } p && File.Exists(p)) ShellOpen.OpenFile(p);
    }

    void Folder(DownloadItem i) => ShellOpen.ShowInFolder(i.Job.FilePath, _mgr.Config.DownloadDir);

    // ------------------------------------------------------------ drag and drop, clipboard
    static string? UrlFrom(IDataObject d)
    {
        string? t = null;
        if (d.GetDataPresent(DataFormats.UnicodeText)) t = d.GetData(DataFormats.UnicodeText) as string;
        else if (d.GetDataPresent(DataFormats.Text)) t = d.GetData(DataFormats.Text) as string;
        var first = t?.Trim().Split('\n')[0].Trim();
        return Intake.IsHttp(first) ? first : null;
    }

    void Window_DragOver(object s, DragEventArgs e) { e.Effects = UrlFrom(e.Data) != null ? DragDropEffects.Copy : DragDropEffects.None; e.Handled = true; }
    void Window_Drop(object s, DragEventArgs e) { if (UrlFrom(e.Data) is { } u) ShowAdd(u); }

    void CheckClipboard()
    {
        if (!UiSettings.Current.WatchClipboard) { ClipBanner.Visibility = Visibility.Collapsed; return; }
        try
        {
            var t = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : null;
            if (t == null || t == _lastClip || t.Length > 2000) return;
            if (Uri.TryCreate(t, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && Path.HasExtension(u.AbsolutePath) && !_items.Any(i => i.Job.Url == t))
            {
                _clipUrl = t; ClipText.Text = "Link in clipboard: " + t; ClipBanner.Visibility = Visibility.Visible;
            }
        }
        catch { }
    }

    void ClipAdd_Click(object s, RoutedEventArgs e)
    {
        var u = _clipUrl; ClipDismiss_Click(s, e);
        if (u != null) ShowAdd(u);
    }

    void ClipDismiss_Click(object s, RoutedEventArgs e) { _lastClip = _clipUrl; ClipBanner.Visibility = Visibility.Collapsed; }

    // ------------------------------------------------------------ closing
    public bool ReallyClose;
    void OnClosing(object? s, CancelEventArgs e)
    {
        UiSettings.Current.SaveOrReport(IsVisible ? this : null);
        if (ReallyClose) return;
        e.Cancel = true;
        if (UiSettings.Current.CloseToTray) Hide();
        else Dispatcher.BeginInvoke(_shell.ExitApp); // no tray mode: closing the window quits EDM
    }
}
