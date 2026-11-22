using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;

namespace EDM.App.Diagnostics;

/// <summary>
/// Diagnostics: <c>EasyDownloadManager.exe --ui-commands &lt;file&gt;</c> polls the file; each line is a command, and the file is deleted once read.
/// Drives the real on-screen UI with no mouse (UI Automation cannot fire the segment buttons' Click). Controls are matched by
/// visible text (button/tab content, or the text of a TextBlock inside it), AutomationId or Name; "label#2" picks the second match.
/// The front window is searched (the active window, else the last one shown), so a modal dialog's controls win over the main window's.
/// Commands: <c>click &lt;label&gt;</c>, <c>text &lt;label&gt;=&lt;value&gt;</c> (TextBox), <c>close</c> (front window, unless it is the main one),
/// <c>dump</c> (writes the front window's controls to &lt;file&gt;.out), <c>wait &lt;ms&gt;</c> (pauses the following lines),
/// <c>select &lt;combo&gt;=&lt;item text&gt;</c>, <c>set &lt;slider&gt;=&lt;number&gt;</c>, <c>key &lt;Key name&gt;</c> (Enter, Escape, Delete, Tab... to the focused element; Enter/Escape also click a dialog's default/cancel button; no modifiers),
/// <c>tray &lt;menu item text&gt;</c> (runs a tray menu item; the popup itself is not shown), <c>move</c> (puts the front window at 1400x880 near the top-left of the secondary monitor, topmost so nothing covers it),
/// <c>shot &lt;label&gt;</c> (captures the secondary monitor's top-left 1500x960 as it is on screen, DWM materials included),
/// <c>sheet &lt;path&gt;</c> (writes the captures since the last sheet as one tiled JPEG, 2 per row, plus each full-size capture as &lt;path&gt;-shots/NN-label.png, and clears them).
/// A command starts once the previous one has finished rendering (dispatcher idle); <c>shot</c> first waits <c>shotdelay</c> ms (default 150).
/// </summary>
static class UiCommands
{
    /// <summary>How long a <c>shot</c> waits for the DWM material and window animations to settle (<c>shotdelay &lt;ms&gt;</c> changes it).</summary>
    static int shotDelayMs = 150;

    public static void Start(string file)
    {
        var queue = new Queue<string>();
        var busy = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        // Runs when the dispatcher is idle again, i.e. the command's layout and rendering have finished; a command that opened or
        // closed a window gets a short extra pause for the window's own animation.
        void Release(int windowsBefore, int extraMs, Action? after = null)
        {
            Application.Current.Dispatcher.BeginInvoke(async () =>
            {
                var changed = Application.Current.Windows.OfType<Window>().Count(w => w.IsVisible) != windowsBefore;
                if (extraMs > 0 || changed) await Task.Delay(Math.Max(extraMs, changed ? 150 : 0));
                after?.Invoke();
                busy = false;
            }, DispatcherPriority.ApplicationIdle);
        }
        timer.Tick += (_, _) =>
        {
            if (File.Exists(file))
            {
                try { foreach (var l in File.ReadAllLines(file)) if (l.Trim().Length > 0) queue.Enqueue(l.Trim()); File.Delete(file); } catch { }
            }
            if (busy || queue.Count == 0) return;
            var parts = queue.Dequeue().Split(' ', 2);
            var arg = parts.Length > 1 ? parts[1].Trim() : "";
            var front = Front();
            var before = Application.Current.Windows.OfType<Window>().Count(w => w.IsVisible);
            busy = true;
            switch (parts[0])
            {
                // modal dialogs block their caller: run the action after this tick returns
                case "click": Application.Current.Dispatcher.BeginInvoke(() => Click(front, arg)); Release(before, 0); break;
                case "select": Application.Current.Dispatcher.BeginInvoke(() => Select(front, arg)); Release(before, 0); break;
                case "set": SetValue(front, arg); Release(before, 0); break;
                case "key": Application.Current.Dispatcher.BeginInvoke(() => PressKey(front, arg)); Release(before, 0); break;
                case "tray": Application.Current.Dispatcher.BeginInvoke(() => Tray(arg)); Release(before, 0); break;
                case "text": SetText(front, arg); Release(before, 0); break;
                case "close": if (front is { } and not MainWindow) front.Close(); Release(before, 0); break;
                case "dump": File.WriteAllLines(file + ".out", Controls(front).Select(c => c.Label)); Release(before, 0); break;
                case "move": Move(front); Release(before, 150); break;
                case "shot": Release(before, shotDelayMs, () => Shot(arg)); break;
                case "sheet": Sheet(arg); Release(before, 0); break;
                case "shotdelay": if (int.TryParse(arg, out var sd)) shotDelayMs = sd; Release(before, 0); break;
                case "wait": Release(before, int.TryParse(arg, out var ms) ? ms : 500); break;
                default: Release(before, 0); break;
            }
        };
        timer.Start();
    }

    [DllImport("user32.dll")] static extern bool SetWindowPos(nint h, nint after, int x, int y, int w, int ht, uint flags);

    static System.Windows.Forms.Screen? Secondary() => System.Windows.Forms.Screen.AllScreens.FirstOrDefault(s => !s.Primary);

    static void Move(Window? w)
    {
        if (w == null || Secondary() is not { } s) return;
        w.WindowState = WindowState.Normal;
        SetWindowPos(new WindowInteropHelper(w).Handle, -1, s.Bounds.X + 40, s.Bounds.Y + 40, 1400, 880, 0x40); // HWND_TOPMOST, SWP_SHOWWINDOW
    }

    static readonly List<(string Label, Bitmap Bmp)> shots = new();

    static void Shot(string label)
    {
        if (Secondary() is not { } s) return;
        var bmp = new Bitmap(1500, 960);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(s.Bounds.X, s.Bounds.Y, 0, 0, bmp.Size);
        shots.Add((label.Length > 0 ? label : (shots.Count + 1).ToString(), bmp));
    }

    static void Sheet(string path)
    {
        if (shots.Count == 0 || path.Length == 0) return;
        const int tw = 760, th = 486;
        var cols = Math.Min(2, shots.Count); var rows = (shots.Count + 1) / 2;
        using var sheet = new Bitmap(cols * tw, rows * th);
        using (var g = Graphics.FromImage(sheet))
        using (var font = new Font("Segoe UI", 13, System.Drawing.FontStyle.Bold))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            for (var i = 0; i < shots.Count; i++)
            {
                int x = i % cols * tw, y = i / cols * th;
                g.DrawImage(shots[i].Bmp, x, y, tw, th);
                g.DrawString(shots[i].Label, font, System.Drawing.Brushes.Yellow, x + 6, y + 4);
            }
        }
        var enc = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
        using var ps = new EncoderParameters(1);
        ps.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 60L);
        sheet.Save(path, enc, ps);
        var dir = Path.Combine(Path.GetDirectoryName(path) ?? "", Path.GetFileNameWithoutExtension(path) + "-shots");
        Directory.CreateDirectory(dir);
        for (var i = 0; i < shots.Count; i++)
            shots[i].Bmp.Save(Path.Combine(dir, $"{i + 1:00}-{string.Concat(shots[i].Label.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch))}.png"), ImageFormat.Png);
        foreach (var s in shots) s.Bmp.Dispose();
        shots.Clear();
    }

    static Window? Front()
    {
        var shown = Application.Current.Windows.OfType<Window>().Where(w => w.IsVisible).ToList();
        return shown.FirstOrDefault(w => w.IsActive) ?? shown.LastOrDefault();
    }

    record Item(string Label, FrameworkElement Element);

    static IEnumerable<Item> Controls(Window? w)
    {
        if (w == null) yield break;
        foreach (var e in Descendants(w).OfType<FrameworkElement>())
        {
            if (e is not (ButtonBase or TabItem or TextBox or ComboBox or Slider) || !e.IsVisible) continue;
            var label = AutomationProperties.GetAutomationId(e) is { Length: > 0 } id ? id : e is ContentControl cc ? TextOf(cc.Content) : e.Name;
            if (e.ToolTip is string { Length: > 0 } tip && (string.IsNullOrEmpty(label) || label.All(ch => ch >= ''))) label = tip; // icon-glyph buttons are named by tooltip
            if (string.IsNullOrEmpty(label)) label = e.Name;
            if (!string.IsNullOrEmpty(label)) yield return new(label, e);
        }
    }

    static string TextOf(object? content) =>
        content as string ?? (content is DependencyObject d ? Descendants(d).OfType<TextBlock>().Select(t => t.Text).FirstOrDefault(t => t.Length > 0) ?? "" : "");

    static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        for (int i = 0, n = VisualTreeHelper.GetChildrenCount(root); i < n; i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            yield return c;
            foreach (var d in Descendants(c)) yield return d;
        }
    }

    static FrameworkElement? Find(Window? w, string arg)
    {
        var name = arg; var nth = 1;
        if (arg.LastIndexOf('#') is > 0 and var h && int.TryParse(arg[(h + 1)..], out var n)) { name = arg[..h]; nth = n; }
        return Controls(w).Where(c => string.Equals(c.Label, name, StringComparison.OrdinalIgnoreCase)
            || string.Equals(AutomationProperties.GetAutomationId(c.Element), name, StringComparison.OrdinalIgnoreCase)).Skip(nth - 1).FirstOrDefault()?.Element;
    }

    /// <summary>What a real mouse click does: ButtonBase.OnClick toggles a toggle button, raises Click, runs the command and closes a dialog for IsCancel/IsDefault.</summary>
    static void Press(ButtonBase b) =>
        typeof(ButtonBase).GetMethod("OnClick", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(b, null);

    static void Click(Window? w, string arg)
    {
        switch (Find(w, arg))
        {
            case TabItem t: t.IsSelected = true; break;
            case ButtonBase b: Press(b); break;
        }
    }

    static void Select(Window? w, string arg)
    {
        var eq = arg.IndexOf('=');
        if (eq <= 0 || Find(w, arg[..eq]) is not ComboBox cb) return;
        var want = arg[(eq + 1)..].Trim();
        foreach (var item in cb.Items)
            if (string.Equals(item is ContentControl cc ? TextOf(cc.Content) : item?.ToString(), want, StringComparison.OrdinalIgnoreCase)) { cb.SelectedItem = item; return; }
    }

    static void SetValue(Window? w, string arg)
    {
        var eq = arg.IndexOf('=');
        if (eq > 0 && Find(w, arg[..eq]) is Slider sl && double.TryParse(arg[(eq + 1)..], System.Globalization.CultureInfo.InvariantCulture, out var v)) sl.Value = v;
    }

    /// <summary>Raises a key press on the focused element, then does what Enter/Escape do in a dialog (its default/cancel button). Modifiers are not supported.</summary>
    static void PressKey(Window? w, string name)
    {
        if (w == null || !Enum.TryParse<Key>(name, true, out var key)) return;
        var target = Keyboard.FocusedElement ?? w;
        if (PresentationSource.FromVisual(w) is not { } src) return;
        foreach (var ev in new[] { Keyboard.PreviewKeyDownEvent, Keyboard.KeyDownEvent })
        {
            var e = new KeyEventArgs(Keyboard.PrimaryDevice, src, Environment.TickCount, key) { RoutedEvent = ev };
            ((UIElement)target).RaiseEvent(e);
            if (e.Handled) return;
        }
        var btn = Descendants(w).OfType<Button>().FirstOrDefault(b => b.IsVisible && b.IsEnabled && (key == System.Windows.Input.Key.Enter ? b.IsDefault : key == System.Windows.Input.Key.Escape && b.IsCancel));
        if (btn != null) Press(btn);
    }

    static void Tray(string text)
    {
        var items = ((App)Application.Current).TrayItems;
        items.FirstOrDefault(i => i.Enabled && string.Equals(i.Text, text, StringComparison.OrdinalIgnoreCase)).Click?.Invoke();
    }

    static void SetText(Window? w, string arg)
    {
        var eq = arg.IndexOf('=');
        if (eq > 0 && Find(w, arg[..eq]) is TextBox tb) tb.Text = arg[(eq + 1)..];
    }
}
