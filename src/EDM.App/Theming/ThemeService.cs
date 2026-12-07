using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace EDM.App.Theming;

/// <summary>Applies <see cref="UiSettings"/> (backdrop material, color: tint and accent) and the system light/dark mode to every window.</summary>
public static class ThemeService
{
    static readonly List<WeakReference<Window>> _windows = new();
    static ResolvedTheme _theme = ThemeResolver.Resolve(new(null, false, "", 0, true, default));
    static Color _lastAccent;
    static bool _lastSysDark;

    /// <summary>Call once <see cref="UiSettings.Current"/> is loaded.</summary>
    public static void Init()
    {
        _lastSysDark = SystemDark(); _lastAccent = SystemAccent();
        Refresh();
    }

    /// <summary>Whether the windows are drawn dark right now.</summary>
    public static bool Dark => _theme.Dark;

    /// <summary>Re-reads the Windows light/dark mode and accent, and restyles when either changed.</summary>
    public static void CheckSystem()
    {
        var d = SystemDark(); var a = SystemAccent();
        if (d == _lastSysDark && a == _lastAccent) return;
        _lastSysDark = d; _lastAccent = a;
        Changed();
    }

    public static void Register(Window w)
    {
        _windows.Add(new(w));
        w.Closed += (_, _) => _windows.RemoveAll(r => !r.TryGetTarget(out var t) || t == w);
        Apply(w);
        // follow Windows: theme and accent changes show up without a restart
        if (new WindowInteropHelper(w).Handle != IntPtr.Zero) Hook(w);
        else w.SourceInitialized += (_, _) => Hook(w);
    }

    const int WM_SETTINGCHANGE = 0x001A, WM_DWMCOLORIZATIONCOLORCHANGED = 0x0320;

    /// <summary>A window that lost its handle before this ran (closed while being shown) has nothing to hook.</summary>
    static void Hook(Window w)
    {
        var handle = new WindowInteropHelper(w).Handle;
        if (handle != IntPtr.Zero) HwndSource.FromHwnd(handle)?.AddHook(WndProc);
    }

    /// <summary>Windows tells every window when the app light/dark mode ("ImmersiveColorSet") or the accent color changes.</summary>
    static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_DWMCOLORIZATIONCOLORCHANGED || (msg == WM_SETTINGCHANGE && Marshal.PtrToStringUni(lParam) == "ImmersiveColorSet"))
            Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, CheckSystem);
        return IntPtr.Zero;
    }

    /// <summary>Re-resolves the theme from the settings and Windows, then restyles every window.</summary>
    public static void Changed()
    {
        Refresh();
        _windows.RemoveAll(r => !r.TryGetTarget(out _));
        foreach (var r in _windows) if (r.TryGetTarget(out var w)) Apply(w);
    }

    /// <summary>Resolves once, then writes the app-wide resources from that one result (windows are restyled by the caller).
    /// The list row sizes are written here too, so a density change applies with the rest of the settings.</summary>
    static void Refresh()
    {
        var s = UiSettings.Current;
        var sa = SystemAccent();
        _theme = ThemeResolver.Resolve(new(
            s.ColorMode switch { ColorMode.Dark => true, ColorMode.Light => false, _ => null },
            s.Backdrop == BackdropMode.None, s.TintHex, s.TintOpacity, SystemDark(), new(sa.R, sa.G, sa.B)));
        ApplyPalette(_theme.Dark);
        ApplyAccent(_theme);
        ListDensity.Apply();
    }

    static void Apply(Window w)
    {
        var t = _theme;
        if (UiSettings.Current.Backdrop == BackdropMode.None)
            WindowBackdrop.Apply(w, BackdropMode.None, t.Dark, Wpf(t.Plain));
        else
            WindowBackdrop.Apply(w, UiSettings.Current.Backdrop, t.Dark, Color.FromArgb(t.TintAlpha, t.Tint.R, t.Tint.G, t.Tint.B));
    }

    static Color Wpf(Rgb c) => Color.FromRgb(c.R, c.G, c.B);

    // ---- system mode
    static bool SystemDark()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v ? v == 0 : true;
        }
        catch { return true; }
    }

    public static Color Parse(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); } catch { return fallback; }
    }

    /// <summary>The accent color chosen in Windows Settings.</summary>
    public static Color SystemAccent() => AccentShade(Shade.Base);

    /// <summary>The seven accent shades Windows derives from the accent, lightest first.</summary>
    enum Shade { Light3, Light2, Light1, Base, Dark1, Dark2, Dark3 }

    /// <summary>Windows keeps the shades as eight RGBA entries in the registry; the Windows Settings page writes them when the accent changes.</summary>
    static Color AccentShade(Shade shade)
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\Accent");
            if (k?.GetValue("AccentPalette") is byte[] p && p.Length >= 28)
            {
                int i = (int)shade * 4;
                return Color.FromRgb(p[i], p[i + 1], p[i + 2]);
            }
        }
        catch { }
        var g = SystemParameters.WindowGlassColor;
        return Color.FromRgb(g.R, g.G, g.B);
    }

    // ---- palette: text and surfaces flip between light and dark. "None" follows the color it paints; the rest follow Windows.
    static void ApplyPalette(bool dark)
    {
        var res = Application.Current.Resources;
        void B(string key, string argb) => res[key] = Freeze(new SolidColorBrush((Color)ColorConverter.ConvertFromString(argb)));
        if (dark)
        {
            B("FgBrush", "#F4FFFFFF"); B("FgDimBrush", "#A6FFFFFF"); B("FgFaintBrush", "#66FFFFFF"); B("FgStrongBrush", "#FFFFFFFF");
            B("CardBrush", "#14FFFFFF"); B("CardHoverBrush", "#22FFFFFF"); B("CardSelectedBrush", "#30FFFFFF"); B("StrokeBrush", "#26FFFFFF");
            B("ControlBrush", "#1AFFFFFF"); B("ControlHoverBrush", "#2EFFFFFF"); B("ControlPressedBrush", "#3CFFFFFF");
            B("CheckBorderBrush", "#40FFFFFF"); B("CheckBorderHoverBrush", "#80FFFFFF"); B("SegHoverBrush", "#18FFFFFF");
            B("TrackBrush", "#22FFFFFF"); B("ThumbBrush", "#55FFFFFF");
            B("PopupBrush", "#FF262B36"); B("MenuBrush", "#FF262A33"); B("MenuBorderBrush", "#33FFFFFF");
        }
        else
        {
            B("FgBrush", "#E6000000"); B("FgDimBrush", "#99000000"); B("FgFaintBrush", "#66000000"); B("FgStrongBrush", "#FF000000");
            B("CardBrush", "#40FFFFFF"); B("CardHoverBrush", "#59FFFFFF"); B("CardSelectedBrush", "#80FFFFFF"); B("StrokeBrush", "#1F000000");
            B("ControlBrush", "#0F000000"); B("ControlHoverBrush", "#1A000000"); B("ControlPressedBrush", "#26000000");
            B("CheckBorderBrush", "#66000000"); B("CheckBorderHoverBrush", "#99000000"); B("SegHoverBrush", "#12000000");
            B("TrackBrush", "#1F000000"); B("ThumbBrush", "#66000000");
            B("PopupBrush", "#FFF9F9F9"); B("MenuBrush", "#FFF9F9F9"); B("MenuBorderBrush", "#26000000");
        }
    }

    static void ApplyAccent(ResolvedTheme t)
    {
        Color a, hi;
        if (!t.AccentFromSystem) { a = Wpf(t.Accent); hi = Wpf(t.AccentHover); }
        else
        {
            // no color, or a gray one with no hue to speak of: the Windows accent's own shades
            a = AccentShade(t.Dark ? Shade.Light2 : Shade.Dark1);
            hi = AccentShade(t.Dark ? Shade.Light3 : Shade.Dark2);
        }
        var res = Application.Current.Resources;
        res["AccentBrush"] = Freeze(new SolidColorBrush(a));
        res["AccentSoftBrush"] = Freeze(new SolidColorBrush(Color.FromArgb(t.Dark ? (byte)0x38 : (byte)0x40, a.R, a.G, a.B)));
        res["AccentHoverBrush"] = Freeze(new SolidColorBrush(hi));
        res["OnAccentBrush"] = Freeze(new SolidColorBrush(Wpf(ThemeResolver.OnAccent(new Rgb(a.R, a.G, a.B), new Rgb(hi.R, hi.G, hi.B)))));
    }

    static Brush Freeze(SolidColorBrush b) { b.Freeze(); return b; }
}
