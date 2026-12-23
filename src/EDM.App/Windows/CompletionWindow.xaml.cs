using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Microsoft.Win32.SafeHandles;
using WinForms = System.Windows.Forms;

namespace EDM.App.Windows;

/// <summary>Shown when a download (or a batch) finishes. The file card can be dragged into Explorer or onto the desktop:
/// a move by default, a copy while Ctrl is held. A moved file's new place becomes its download's file path.</summary>
public partial class CompletionWindow : Window
{
    readonly DownloadManager _mgr;
    /// <summary>The finished downloads whose files are still where they were saved.</summary>
    readonly List<DownloadJob> _jobs;
    List<string> Paths => _jobs.Select(j => j.FilePath!).ToList();
    string? _movedTo;
    Point _down;
    bool _pressed;
    // what the last drag-feedback tick saw
    bool _copy, _overExplorer;
    nint _cachedWnd;
    bool _cachedExplorer;
    static readonly Lazy<(Cursor? move, Cursor? copy, Cursor? none)> Cursors = new(() => (Load(2), Load(3), Load(1)));

    public CompletionWindow(string heading, string subtitle, IEnumerable<DownloadJob> jobs, DownloadManager mgr)
    {
        InitializeComponent();
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        _mgr = mgr;
        _jobs = jobs.Where(j => j.FilePath != null && File.Exists(j.FilePath)).ToList();
        var paths = Paths;
        Head.Text = heading;
        Title = heading;
        if (paths.Count == 0) { Card.Visibility = Visibility.Collapsed; Hint.Visibility = Visibility.Collapsed; FolderBtn.IsEnabled = false; return; }
        if (paths.Count == 1)
        {
            NameText.Text = Path.GetFileName(paths[0]);
            long len = 0; try { len = new FileInfo(paths[0]).Length; } catch { }
            InfoText.Text = JobText.Size(len) + "  ·  " + Path.GetDirectoryName(paths[0]);
            FileIcon.Source = IconOf(paths[0]);
            if (ShellOpen.SourcePage(_jobs[0]) is { } source)
            {
                SourceText.Text = "From: " + source;
                SourceText.ToolTip = source;
                SourceText.Tag = source;
                SourceText.Visibility = Visibility.Visible;
            }
        }
        else
        {
            NameText.Text = subtitle;
            InfoText.Text = paths.Count + " files  ·  " + Path.GetDirectoryName(paths[0]);
            FileIcon.Source = IconOf(paths[0]);
            Card.Cursor = System.Windows.Input.Cursors.Arrow; // a batch has no single file to open; drag only
            Card.ToolTip = "Drag to move them.";
        }
        Card.PreviewMouseLeftButtonDown += (_, e) => { _down = e.GetPosition(this); _pressed = true; };
        Card.PreviewMouseLeftButtonUp += (_, _) =>
        {
            // a press-release without a drag = click: open the file
            if (_pressed && _jobs.Count == 1) Open_Click(this, null!);
            _pressed = false;
        };
        Card.PreviewMouseMove += Card_Move;
        SourceInitialized += (_, _) => Place();
    }

    /// <summary>
    /// Bottom-center of the work area of the monitor the main window is on, or the primary monitor while the main window is hidden.
    /// Every window takes the same place, so the newest covers the earlier ones exactly. Done once, in pixels, with the scaling of
    /// that monitor, so nothing depends on the scaling of the monitor the window happens to start on.
    /// </summary>
    void Place()
    {
        var main = Application.Current.Windows.OfType<MainWindow>().FirstOrDefault(w => w.IsVisible && w.WindowState != WindowState.Minimized);
        var screen = main != null ? WinForms.Screen.FromHandle(new WindowInteropHelper(main).Handle) : WinForms.Screen.PrimaryScreen!;
        var wa = screen.WorkingArea;
        var mon = MonitorFromPoint(new POINT { X = wa.X + wa.Width / 2, Y = wa.Y + wa.Height / 2 }, 2 /* MONITOR_DEFAULTTONEAREST */);
        double scale = GetDpiForMonitor(mon, 0 /* MDT_EFFECTIVE_DPI */, out var dpiX, out _) == 0 ? dpiX / 96.0 : 1.0;
        Measure(new Size(Width, double.PositiveInfinity));
        int w = (int)Math.Round(Width * scale), h = (int)Math.Round(DesiredSize.Height * scale), margin = (int)Math.Round(16 * scale);
        int x = wa.X + (wa.Width - w) / 2, y = Math.Max(wa.Y, wa.Bottom - h - margin);
        // position only: WPF sizes the window itself for the monitor it lands on
        SetWindowPos(new WindowInteropHelper(this).Handle, 0, x, y, 0, 0, 0x0015 /* SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE */);
    }

    static BitmapSource? IconOf(string path)
    {
        try
        {
            using var ic = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (ic == null) return null;
            return Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        }
        catch { return null; }
    }

    void Card_Move(object s, MouseEventArgs e)
    {
        if (!_pressed || e.LeftButton != MouseButtonState.Pressed) return;
        var d = e.GetPosition(this) - _down;
        if (Math.Abs(d.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(d.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        _pressed = false;
        var files = Paths.Where(File.Exists).ToArray();
        if (files.Length == 0) return;
        var before = _jobs.ToDictionary(j => j, j => MovedFile.Before(j.FilePath!));
        _copy = false; _overExplorer = false; _cachedWnd = 0;
        var data = new DataObject(DataFormats.FileDrop, files);
        // "Preferred DropEffect" = MOVE: Explorer does the move itself (also across drives) and removes only what it really moved
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes(2)));
        var fx = DragDrop.DoDragDrop(Card, data, DragDropEffects.Move | DragDropEffects.Copy);
        if (fx == DragDropEffects.Copy) { Hint.Text = "Copied."; return; }
        var drop = GetCursorPos(out var pt) ? GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */) : 0;
        // an optimized move can report None; what counts is whether the files left their place
        _ = TrackMoveAsync(before, drop, fx == DragDropEffects.Move);
    }

    /// <summary>Follows the files after a drop (see <see cref="MoveTracker"/>); the tracking goes on after this window closes, the card shows it while open.</summary>
    async Task TrackMoveAsync(Dictionary<DownloadJob, MovedFile> before, nint drop, bool moveReported)
    {
        var gone = await MoveTracker.FollowAsync(_mgr, before, drop, moveReported, (job, now) =>
        {
            _movedTo = now;
            if (_jobs.Remove(job) && IsLoaded) Refresh();
        });
        // a file that left without turning up is gone from here as well
        if (_jobs.RemoveAll(gone.Contains) > 0 && IsLoaded) Refresh();
    }

    void Refresh()
    {
        Hint.Text = _movedTo != null ? "Moved to " + Path.GetDirectoryName(_movedTo) : "Moved.";
        if (_jobs.Count == 0) { Card.IsEnabled = false; Card.Opacity = 0.5; FolderBtn.IsEnabled = _movedTo != null; }
    }

    protected override void OnGiveFeedback(GiveFeedbackEventArgs e)
    {
        base.OnGiveFeedback(e);
        _copy = (GetKeyState(0x11) & 0x8000) != 0; // Ctrl
        _overExplorer = IsExplorerUnderCursor();
        var (move, copy, none) = Cursors.Value;
        if (!_overExplorer || move == null || copy == null || none == null) return; // other targets keep the system cursor
        e.UseDefaultCursors = false;
        Mouse.SetCursor(e.Effects == DragDropEffects.None ? none : _copy ? copy : move);
        e.Handled = true;
    }

    bool IsExplorerUnderCursor()
    {
        if (!GetCursorPos(out var pt)) return false;
        var w = GetAncestor(WindowFromPoint(pt), 2 /* GA_ROOT */);
        if (w == 0) return false;
        if (w == _cachedWnd) return _cachedExplorer;
        _cachedWnd = w;
        try
        {
            GetWindowThreadProcessId(w, out var pid);
            using var proc = Process.GetProcessById((int)pid);
            _cachedExplorer = string.Equals(proc.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase);
        }
        catch { _cachedExplorer = false; }
        return _cachedExplorer;
    }

    void Open_Click(object s, RoutedEventArgs e)
    {
        if (_jobs.Count > 0) ShellOpen.OpenFile(_jobs[0].FilePath!);
        Close();
    }

    void Source_Click(object s, RoutedEventArgs e) => ShellOpen.OpenUrl(SourceText.Tag as string);

    void Folder_Click(object s, RoutedEventArgs e)
    {
        var p = _jobs.Count > 0 ? _jobs[0].FilePath : _movedTo;
        if (p != null) ShellOpen.Reveal(p);
        Close();
    }

    void Close_Click(object s, RoutedEventArgs e) => Close();

    // ------------------------------------------------------------- native
    // The drag cursors Windows itself uses live in ole32.dll: 1 no drop, 2 move, 3 copy.
    static Cursor? Load(int id)
    {
        try
        {
            var h = LoadLibrary("ole32.dll");
            var c = h == 0 ? 0 : LoadCursor(h, id);
            return c == 0 ? null : CursorInteropHelper.Create(new SafeFileHandle(c, false));
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [DllImport("user32.dll")] static extern nint MonitorFromPoint(POINT p, uint flags);
    [DllImport("shcore.dll")] static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern short GetKeyState(int key);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(POINT p);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint hwnd, int flags);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern nint LoadLibrary(string file);
    [DllImport("user32.dll")] static extern nint LoadCursor(nint module, int id);
}
