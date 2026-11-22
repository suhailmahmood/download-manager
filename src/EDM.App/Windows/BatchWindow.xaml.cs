using System.Windows;
using System.Windows.Controls;

namespace EDM.App.Windows;

/// <summary>
/// Adds many URLs in one go, tagged as one batch: either a numbered sequence (photo-001.png ... photo-120.png) built from a
/// URL with a * and a range, or a list of URLs pasted one per line. In a list, video pages are recognised and extracted.
/// </summary>
public partial class BatchWindow : Window
{
    readonly Intake _intake;
    // canceled when the window closes (X, Esc, Close): extraction stops and nothing more gets added
    readonly CancellationTokenSource _closeCts = new();
    BatchKind _kind = BatchKind.Range;
    BatchPadding _padding = BatchPadding.Auto;
    bool _ready, _busy;

    readonly DownloadManager _mgr;

    public BatchWindow(DownloadManager mgr)
    {
        InitializeComponent();
        _mgr = mgr;
        // the record can come from a pool thread when the list held video pages
        _intake = new Intake(mgr, onBatch: b => Dispatcher.Invoke(() => BatchHistory.Add(b)));
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        DirBox.Text = mgr.Config.DownloadDir;
        try
        {
            var t = Clipboard.ContainsText() ? Clipboard.GetText().Trim() : "";
            var lines = BatchInput.Lines(t);
            if (t.Contains('*') && Uri.TryCreate(t.Replace("*", "1"), UriKind.Absolute, out _)) PatternBox.Text = t;
            else if (lines.Count > 1 && lines.All(Intake.IsHttp)) { UrlsBox.Text = string.Join(Environment.NewLine, lines); _kind = BatchKind.List; }
        }
        catch { }
        SegmentButtons.Fill(KindModes, new[] { (BatchKind.Range, "Numbered sequence"), (BatchKind.List, "List of URLs") }, () => _kind, k =>
        {
            _kind = k;
            Dispatcher.InvokeAsync(() => InputBox.Focus()); // once the chosen panel is shown
        }, Update);
        SegmentButtons.Fill(LenModes, new[] { (BatchPadding.Auto, "Auto"), (BatchPadding.None, "None"), (BatchPadding.Custom, "Custom") }, () => _padding, k => _padding = k, Update);
        // the wheel scrolls the long first and last links sideways
        EndsScroll.PreviewMouseWheel += (_, e) =>
        {
            if (EndsScroll.ScrollableWidth <= 0) return;
            EndsScroll.ScrollToHorizontalOffset(EndsScroll.HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };
        Loaded += (_, _) => InputBox.Focus();
        _ready = true;
        Update();
    }

    /// <summary>Id of the batch this window added; null if nothing was added.</summary>
    public string? AddedBatchId { get; private set; }

    TextBox InputBox => _kind == BatchKind.List ? UrlsBox : PatternBox;

    protected override void OnClosed(EventArgs e) { _closeCts.Cancel(); base.OnClosed(e); }

    void Input_Changed(object s, TextChangedEventArgs e) { if (_ready) Update(); }

    void Browse_Click(object s, RoutedEventArgs e) => FolderPicker.Into(DirBox, "Save this batch to");

    /// <summary>Builds the link list. Null with a message in <paramref name="error"/> when the input is not usable yet.</summary>
    List<string>? Build(out string? error) => _kind == BatchKind.List
        ? BatchInput.Pasted(UrlsBox.Text, out error)
        : BatchInput.Sequence(PatternBox.Text, FromBox.Text, ToBox.Text, _padding, LenBox.Text, out error);

    void Update()
    {
        var isList = _kind == BatchKind.List;
        RangePanel.Visibility = isList ? Visibility.Hidden : Visibility.Visible;
        ListPanel.Visibility = isList ? Visibility.Visible : Visibility.Hidden;
        PatternHint.Visibility = PatternBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LenBox.IsEnabled = _padding == BatchPadding.Custom;
        var list = Build(out var err);
        Err.Text = err ?? "";
        OkBtn.IsEnabled = list != null && !_busy;
        CountText.Text = BatchInput.Count(_kind, list, UrlsBox.Text);
        // numbered kind: the first and last link, to check the expansion; list kind: which sites the links are on
        FirstText.Text = !isList ? list?[0] ?? "" : "";
        LastText.Text = !isList ? list?[^1] ?? "" : "";
        EndsLabels.Visibility = EndsScroll.Visibility = isList ? Visibility.Hidden : Visibility.Visible;
        SitesText.Visibility = isList ? Visibility.Visible : Visibility.Hidden;
        SitesText.Text = isList && list != null ? BatchInput.Sites(list) : "";
        // the name the batch gets when the field stays empty
        NameHint.Text = BatchNameBox.Text.Length > 0 ? "" : list == null ? "Batch name" : DefaultName(list);
    }

    /// <summary>The name used when the field is empty; numbered after every batch on record, including cleared ones.</summary>
    string DefaultName(List<string> list) =>
        Intake.DefaultBatchName(list, BatchHistory.All.Select(b => b.Name).Concat(_mgr.Jobs.Select(j => j.Request.BatchName).OfType<string>()));

    /// <summary>While links are being added, everything but Close is locked.</summary>
    void SetBusy(bool busy)
    {
        _busy = busy;
        KindModes.IsEnabled = RangePanel.IsEnabled = ListPanel.IsEnabled = Target.IsEnabled = !busy;
        OkBtn.IsEnabled = !busy && Build(out _) != null;
    }

    async void Ok_Click(object s, RoutedEventArgs e)
    {
        var list = Build(out _);
        if (list == null || _busy) return;
        if (SettingsDraft.CheckTargetDir(DirBox.Text, out var dir) is { } dirErr) { Err.Text = dirErr; return; }
        SetBusy(true);
        Err.SetResourceReference(TextBlock.ForegroundProperty, "FgDimBrush");
        var opts = new IntakeOptions
        {
            Batch = true, Confirmed = true, BatchName = BatchNameBox.Text.Trim() is { Length: > 0 } n ? n : DefaultName(list), OutputDir = dir,
            AsPage = _kind == BatchKind.List ? null : false, // numbered links are always files, never pages to extract
        };
        IntakeResult res;
        try { res = await _intake.AddAsync(list, opts, _closeCts.Token, (n, total) => Dispatcher.InvokeAsync(() => Err.Text = $"Adding {n} of {total} ...")); }
        catch (OperationCanceledException) { return; } // the window was closed: what was added stays, nothing more is
        catch (Exception ex)
        {
            SetBusy(false);
            Err.SetResourceReference(TextBlock.ForegroundProperty, "ErrBrush");
            Err.Text = ex.Message;
            return;
        }
        AddedBatchId = res.BatchId;
        if (res.Failures.Count > 0)
        {
            const int Shown = 5;
            var links = string.Join("\n", res.Failures.Take(Shown).Select(f => f.Link));
            var more = res.Failures.Count > Shown ? $"\n... and {res.Failures.Count - Shown} more" : "";
            DialogWindow.Info(this, res.Added.Count == 0 ? "No URLs were added" : "Some URLs were skipped",
                $"{res.Failures.Count} of {list.Count} URLs could not be added:\n{links}{more}");
        }
        Close();
    }
}
