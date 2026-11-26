using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using WinForms = System.Windows.Forms;

namespace EDM.App.Windows;

public partial class SettingsWindow : Window
{
    readonly DownloadManager _mgr;
    /// <summary>The engine settings being edited: the folder check and the save go through it.</summary>
    readonly SettingsDraft _draft;
    readonly AutoUpdateToggle _autoUpdate;
    /// <summary>The look is previewed live on the app's settings and put back on close unless saved.</summary>
    readonly UiPreview _preview = new(UiSettings.Current);
    UiSettings _ui => _preview.Live;
    bool _loading = true;

    // The empty color is the Windows accent. The rest are the Files app's color presets (same names, same colors), plus a few from
    // the Windows accent palette to fill the second row. The custom-color swatch follows the first.
    static readonly (string Name, string Hex)[] ColorPresets =
    {
        // around the color wheel: warm hues from yellow to violet, then indigo through blue and teal to green and olive, then two neutrals
        ("System accent", ""),
        ("Yellow Gold", "#FFB900"), ("Gold", "#FF8C00"), ("Orange Bright", "#F7630C"), ("Rust", "#DA3B01"), ("Brick Red", "#D13438"),
        ("Red", "#E81123"), ("Rose Bright", "#EA005E"), ("Plum Light", "#E3008C"), ("Orchid Light", "#C239B3"), ("Violet Red", "#881798"),
        ("Iris Spring", "#744DA9"), ("Purple Shadow Dark", "#6B69D6"), ("Navy Blue", "#0063B1"), ("Default Blue", "#0078D7"), ("Cool Blue Bright", "#0099BC"),
        ("Seafoam", "#00B7C3"), ("Mint Light", "#00B294"), ("Turf Green", "#00CC6A"), ("Green", "#107C10"), ("Meadow Green", "#498205"),
        ("Camouflage Desert", "#847545"), ("Overcast", "#767676"),
    };

    static readonly Dictionary<BackdropMode, string> Notes = new()
    {
        [BackdropMode.None] = "Plain window in the light or dark color. Tint strength blends it toward the color.",
        [BackdropMode.Mica] = "Subtle wallpaper-tinted material (Windows 11).",
        [BackdropMode.MicaAlt] = "Mica with stronger contrast (Windows 11).",
        [BackdropMode.Acrylic] = "Frosted blur of what is behind the window (Windows 11 22H2+).",
        [BackdropMode.ThinAcrylic] = "Acrylic with a lighter, more see-through base layer.",
        [BackdropMode.Blur] = "Classic blur-behind, tinted by the color.",
    };

    public SettingsWindow(DownloadManager mgr)
    {
        InitializeComponent();
        Loaded += (_, _) => FitToPage(false, center: true);
        DpiChanged += (_, _) => Dispatcher.BeginInvoke(() => FitToPage(false), System.Windows.Threading.DispatcherPriority.Loaded);
        _mgr = mgr;
        _draft = SettingsDraft.Of(mgr.Config);
        _autoUpdate = new AutoUpdateToggle(_draft, ToolUpdates.Current.Auto);
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        ConnBox.Text = _draft.Connections;
        ParallelBox.Text = _draft.MaxConcurrentJobs;
        LimitBox.Text = _draft.SpeedLimitKBps;
        DirBox.Text = _draft.DownloadDir;
        foreach (var (value, label) in SettingsDraft.VideoCodecs) CodecBox.Items.Add(new ComboBoxItem { Content = label, Tag = value, IsSelected = value == _draft.VideoCodec });
        foreach (var q in AppConfig.VideoQualities) VideoQualityBox.Items.Add(new ComboBoxItem { Content = SettingsDraft.QualityLabel(q), Tag = q, IsSelected = q == _draft.VideoQuality });
        // Browse, Locate, Download and Update share one width: just enough for the widest label.
        var buttonWidth = new[] { "Browse…", "Locate…", "Download", "Update" }.Max(label =>
        {
            var b = new Button { Content = label };
            b.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return b.DesiredSize.Width;
        });
        foreach (var b in new[] { DirBrowse, FfBrowse, FfGet, YtBrowse, YtGet, DnBrowse, DnGet }) b.Width = buttonWidth;
        foreach (var t in new[] { Ff, Yt, Dn }) t.ShowSource();
        TimeBox.IsChecked = _draft.UseServerFileTime;
        AwakeBox.IsChecked = _draft.KeepAwake;
        StartBox.IsChecked = WinStartup.IsEnabled();
        DataPath.Text = AppConfig.Dir;
        ShowHostStatus();
        TrayBox.IsChecked = _ui.CloseToTray;
        NotifyBox.IsChecked = _ui.Notifications;
        DoneWinBox.IsChecked = _ui.CompletionWindow;
        ConfirmBox.IsChecked = _ui.ConfirmStart;
        ProgBox.IsChecked = _ui.ShowProgressWindow;
        ClipBox.IsChecked = _ui.WatchClipboard;
        TintSlider.Value = _ui.TintOpacity;
        TintPct.Text = _ui.TintOpacity + "%";
        TintHex.Text = _ui.TintHex;

        SegmentButtons.Fill(ColorModes, Enum.GetValues<ColorMode>().Select(m => (m, m.ToString())), () => _ui.ColorMode, m => _ui.ColorMode = m, ThemeService.Changed);
        SegmentButtons.Fill(DensityModes, new[] { (0, "Comfortable"), (1, "Compact"), (2, "Dense") }, () => _ui.ListDensity, lvl => _ui.ListDensity = lvl, ThemeService.Changed);
        SegmentButtons.Fill(DeleteModes, new[] { (DeleteAction.Ask, "Ask"), (DeleteAction.ListOnly, "Remove from list"), (DeleteAction.WithFile, "Delete file too") },
            () => _ui.DeleteAction, m => _ui.DeleteAction = m);
        SegmentButtons.Fill(Modes, Enum.GetValues<BackdropMode>().Select(m => (m, m.ToString())), () => _ui.Backdrop, m => _ui.Backdrop = m, () => { SyncModes(); ThemeService.Changed(); });
        foreach (var (name, h) in ColorPresets)
        {
            TintSwatches.Children.Add(Swatch(h, name, () => TintHex.Text = h));
            if (h.Length == 0) TintSwatches.Children.Add(CustomSwatch(TintHex));
        }
        MarkSelected(TintSwatches, TintHex.Text);
        SyncModes();
        UpdateTools();
        ToolAutoUpdate.InstallingChanged += AutoInstallChanged;
        ToolAutoUpdate.ProgressChanged += AutoProgressChanged;
        Closed += (_, _) => { _toolCts.Cancel(); ToolAutoUpdate.InstallingChanged -= AutoInstallChanged; ToolAutoUpdate.ProgressChanged -= AutoProgressChanged; };
        foreach (var t in new[] { Ff, Yt, Dn })
            foreach (var r in new[] { t.RadPath, t.RadLocal, t.RadOwn }) r.Click += (_, _) => { t.ReadSource(); t.Done = null; UpdateTools(t); };
        DirBox.TextChanged += (_, _) => UpdateDirNote();
        UpdateDirNote();
        _loading = false;
    }

    const string CustomTag = "*custom";

    /// <summary>The custom-color swatch: a color wheel dot that opens the color picker for the given hex box. While the color is not
    /// one of the presets, the wheel's center shows it and the swatch is the selected one.</summary>
    Button CustomSwatch(TextBox target)
    {
        var current = new System.Windows.Shapes.Ellipse
        {
            Width = 10, Height = 10, Stroke = Brushes.White, StrokeThickness = 1.5, Visibility = Visibility.Collapsed,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var dot = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = HueWheel, Child = current,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 255, 255, 255)), BorderThickness = new Thickness(1),
        };
        var tile = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Child = dot };
        var b = new Button { Content = tile, ToolTip = "Custom color", Style = (Style)FindResource("IconButton"), Width = 30, Height = 30, Margin = new Thickness(0, 0, 4, 0), Tag = CustomTag };
        b.Click += (_, _) => ColorPickerPopup.Show(b, target);
        return b;
    }

    static readonly Brush HueWheel = BuildHueWheel();

    /// <summary>A color wheel: hue wedges at the saturation and lightness of the preset colors, fading to a soft white center.</summary>
    static Brush BuildHueWheel()
    {
        const int n = 36;
        static Point At(double deg) => new(0.5 + 0.5 * Math.Sin(deg * Math.PI / 180), 0.5 - 0.5 * Math.Cos(deg * Math.PI / 180));
        var g = new DrawingGroup();
        for (int i = 0; i < n; i++)
        {
            double from = i * 360.0 / n, to = from + 360.0 / n + 1.5; // the overlap hides anti-aliasing seams between wedges
            var fig = new PathFigure { StartPoint = new Point(0.5, 0.5), IsClosed = true, IsFilled = true };
            fig.Segments.Add(new LineSegment(At(from), false));
            fig.Segments.Add(new ArcSegment(At(to), new Size(0.5, 0.5), 0, false, SweepDirection.Clockwise, false));
            var c = ThemeResolver.FromHsl(from + 180.0 / n, 0.85, 0.55);
            g.Children.Add(new GeometryDrawing(new SolidColorBrush(Color.FromRgb(c.R, c.G, c.B)), null, new PathGeometry(new[] { fig })));
        }
        var core = new RadialGradientBrush(new GradientStopCollection { new(Color.FromArgb(0xD0, 255, 255, 255), 0), new(Color.FromArgb(0, 255, 255, 255), 0.7) });
        g.Children.Add(new GeometryDrawing(core, null, new EllipseGeometry(new Point(0.5, 0.5), 0.5, 0.5)));
        var brush = new DrawingBrush(g) { Stretch = Stretch.Fill };
        brush.Freeze();
        return brush;
    }

    Button Swatch(string hex, string tip, Action onClick)
    {
        var col = hex.Length == 0 ? ThemeService.SystemAccent() : ThemeService.Parse(hex, Colors.Gray);
        var content = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(col),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x80, 255, 255, 255)), BorderThickness = new Thickness(1),
        };
        if (hex.Length == 0)
            content.Child = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 11, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        // tile behind the dot: filled like the hover effect when this swatch is the current value
        var tile = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Background = Brushes.Transparent, Child = content };
        var b = new Button { Content = tile, ToolTip = tip, Style = (Style)FindResource("IconButton"), Width = 30, Height = 30, Margin = new Thickness(0, 0, 4, 0), Tag = hex };
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Give the swatch whose color is the current value the hover look; a valid color that is no preset selects the custom swatch.</summary>
    static void MarkSelected(Panel swatches, string current)
    {
        current = current.Trim();
        var buttons = swatches.Children.OfType<Button>().ToList();
        bool custom = IsHex(current) && !buttons.Any(x => string.Equals((string)x.Tag, current, StringComparison.OrdinalIgnoreCase));
        foreach (var b in buttons)
        {
            bool isCustom = (string)b.Tag == CustomTag;
            var on = isCustom ? custom : string.Equals((string)b.Tag, current, StringComparison.OrdinalIgnoreCase);
            var tile = (Border)b.Content;
            if (isCustom && tile.Child is Border { Child: System.Windows.Shapes.Ellipse dot })
            {
                dot.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
                if (custom) dot.Fill = new SolidColorBrush(ThemeService.Parse(current, Colors.Gray));
            }
            if (on) tile.SetResourceReference(Border.BackgroundProperty, "ControlHoverBrush");
            else tile.Background = Brushes.Transparent;
        }
    }

    void SyncModes()
    {
        foreach (ToggleButton b in Modes.Children) b.IsChecked = (BackdropMode)b.Tag == _ui.Backdrop;
        ModeNote.Text = Notes.GetValueOrDefault(_ui.Backdrop, "");
    }


    // ---- download folder
    /// <summary>Shows the draft's note for the folder in the box; true when the folder is usable.</summary>
    bool UpdateDirNote()
    {
        _draft.DownloadDir = DirBox.Text;
        var (text, error) = _draft.DirNote();
        DirNote.SetResourceReference(TextBlock.ForegroundProperty, error ? "ErrBrush" : "FgFaintBrush");
        DirNote.Text = text;
        DirNote.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        return !error;
    }

    void Tint_Changed(object s, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading) return;
        _ui.TintOpacity = (int)TintSlider.Value; TintPct.Text = _ui.TintOpacity + "%"; ThemeService.Changed();
    }

    void TintHex_Changed(object s, TextChangedEventArgs e)
    {
        TintHint.Visibility = TintHex.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_loading)
        {
            var t = TintHex.Text.Trim();
            if (t.Length == 0 || IsHex(t)) { _ui.TintHex = t; ThemeService.Changed(); }
        }
        MarkSelected(TintSwatches, TintHex.Text);
    }

    static bool IsHex(string t) =>
        t.Length == 7 && t[0] == '#' && t.Skip(1).All(Uri.IsHexDigit);

    void BrowseDir_Click(object s, RoutedEventArgs e) => FolderPicker.Into(DirBox, "Download folder");

    void OpenData_Click(object s, RoutedEventArgs e) => ShellOpen.OpenFolder(AppConfig.Dir, create: true);

    /// <summary>Shows whether the browsers reach this copy's edm.exe.</summary>
    void ShowHostStatus()
    {
        var exe = BrowserHost.FindCli();
        if (exe == null)
        {
            HostStatus.Text = "edm.exe was not found beside EDM, so the extension cannot reach it.";
            HostBtn.IsEnabled = false;
            return;
        }
        var (chromium, firefox) = BrowserHost.Status(exe);
        HostStatus.Text = (chromium, firefox) switch
        {
            (true, true) => "Registered for Chrome, Edge and Firefox",
            (true, false) => "Registered for Chrome and Edge, not Firefox",
            (false, true) => "Registered for Firefox, not Chrome and Edge",
            _ => "Not registered: the extension cannot reach EDM",
        };
        HostBtn.Content = chromium && firefox ? "Register again" : "Register";
    }

    void RegisterHost_Click(object s, RoutedEventArgs e)
    {
        var exe = BrowserHost.FindCli();
        if (exe == null) return;
        try { BrowserHost.Register(exe, BrowserHost.ChromeId, BrowserHost.FirefoxId); }
        catch (Exception ex) { DialogWindow.Info(this, "Could not register", ex.Message); }
        ShowHostStatus();
    }

    void Tab_Click(object s, RoutedEventArgs e)
    {
        var page = (string)((ToggleButton)s).Tag;
        foreach (ToggleButton t in Tabs.Children) t.IsChecked = (string)t.Tag == page;
        foreach (var name in new[] { "PageAppearance", "PageDownloads", "PageBehavior", "PageTools", "PageAdvanced" })
            ((UIElement)FindName(name)).Visibility = name == page ? Visibility.Visible : Visibility.Collapsed;
        PageScroll.ScrollToTop();
        FitToPage(true);
        if (page == "PageTools") MarkAutoUpdatesSeen();
    }

    /// <summary>Resizes the window so the visible page fills the scroll area exactly, within the screen's work area.</summary>
    void FitToPage(bool animate, bool center = false)
    {
        UpdateLayout();
        PageHost.Measure(new Size(PageScroll.ActualWidth, double.PositiveInfinity));
        var wa = CurrentWorkArea();
        double height = Math.Clamp(Height + PageHost.DesiredSize.Height - PageScroll.ActualHeight + 1, MinHeight, wa.Height);
        double top = !center ? Top
            : Owner is { WindowState: WindowState.Normal } o ? o.Top + (o.ActualHeight - height) / 2
            : Owner == null ? wa.Top + (wa.Height - height) / 2 : Top;
        top = Math.Clamp(top, wa.Top, Math.Max(wa.Top, wa.Bottom - height));
        if (!animate) { Height = height; Top = top; return; }
        Glide(HeightProperty, height);
        if (top != Top) Glide(TopProperty, top);
    }

    /// <summary>Work area (DIPs) of the monitor the window is on; SystemParameters.WorkArea only knows the primary one.</summary>
    Rect CurrentWorkArea()
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var r = WinForms.Screen.FromHandle(hwnd).WorkingArea;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        return new Rect(r.X / dpi.DpiScaleX, r.Y / dpi.DpiScaleY, r.Width / dpi.DpiScaleX, r.Height / dpi.DpiScaleY);
    }

    /// <summary>Eases a window property to its target, then leaves it as a plain value: a held animation would override the plain sets of the next unanimated fit.</summary>
    void Glide(DependencyProperty prop, double to)
    {
        var anim = new System.Windows.Media.Animation.DoubleAnimation(to, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut },
            FillBehavior = System.Windows.Media.Animation.FillBehavior.Stop,
        };
        // no scroll bar flashing while the window is mid-resize
        PageScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        anim.Completed += (_, _) => { SetValue(prop, to); PageScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; };
        BeginAnimation(prop, anim);
    }

    void Save_Click(object s, RoutedEventArgs e)
    {
        if (!UpdateDirNote()) { DirBox.Focus(); return; }
        _draft.Connections = ConnBox.Text;
        _draft.MaxConcurrentJobs = ParallelBox.Text;
        _draft.SpeedLimitKBps = LimitBox.Text;
        _draft.UseServerFileTime = TimeBox.IsChecked == true;
        _draft.KeepAwake = AwakeBox.IsChecked == true;
        if (CodecBox.SelectedItem is ComboBoxItem { Tag: string codec }) _draft.VideoCodec = codec;
        if (VideoQualityBox.SelectedItem is ComboBoxItem { Tag: int quality }) _draft.VideoQuality = quality;

        try { _draft.Commit(_mgr); }
        catch (Exception ex) { DialogWindow.Info(this, "Settings could not be saved", ex.Message); return; }

        try { WinStartup.Set(StartBox.IsChecked == true); }
        catch (Exception ex) { DialogWindow.Info(this, "Could not change Start with Windows", ex.Message); }
        _ui.CloseToTray = TrayBox.IsChecked == true;
        _ui.Notifications = NotifyBox.IsChecked == true;
        _ui.CompletionWindow = DoneWinBox.IsChecked == true;
        _ui.ShowProgressWindow = ProgBox.IsChecked == true;
        _ui.ConfirmStart = ConfirmBox.IsChecked == true;
        _mgr.ConfirmStarts = _ui.ConfirmStart;
        _ui.WatchClipboard = ClipBox.IsChecked == true;
        var (auto, checkNow) = _autoUpdate.Save();
        if (auto != ToolUpdates.Current.Auto) { ToolUpdates.Current.Auto = auto; ToolUpdates.Current.Save(); }
        if (checkNow) ToolAutoUpdate.CheckNow();
        _ui.SaveOrReport(this);
        _preview.Keep();
        ThemeService.Changed();
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _preview.Revert(); // canceled: undo the live theme preview
    }
}
