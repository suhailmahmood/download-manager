using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace EDM.App.Theming;

public enum BackdropMode
{
    None,
    Mica,
    MicaAlt,
    Acrylic,     // system Acrylic (DWMSBT_TRANSIENTWINDOW), Win11 22H2+
    ThinAcrylic, // accent-policy acrylic with the Files app's "Thin Acrylic" base layer; the tint is painted over it
    Blur,        // undocumented accent blur, tinted through the accent policy (same as the Windhawk mod)
}

/// <summary>
/// The translucent material behind each EDM window, set through DWM. <see cref="ThemeService"/> calls <see cref="Apply"/> for
/// every registered window, before or after it is shown, and again whenever the material, tint or light/dark mode changes.
/// The see-through materials need Windows 11 22H2+, and nothing opaque may cover the window's client area; app.manifest
/// declares PerMonitorV2 so Windows does not bitmap-stretch (blur) the window.
/// </summary>
public static class WindowBackdrop
{
    // DWM_SYSTEMBACKDROP_TYPE
    private const int DWMSBT_AUTO = 0;
    private const int DWMSBT_NONE = 1;
    private const int DWMSBT_MAINWINDOW = 2;      // Mica
    private const int DWMSBT_TRANSIENTWINDOW = 3; // Acrylic
    private const int DWMSBT_TABBEDWINDOW = 4;    // Mica Alt

    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_SYSTEMBACKDROP_TYPE = 38;
    private const int DWMWA_CAPTION_COLOR = 35;
    private const int DWMWA_TEXT_COLOR = 36;

    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;
    private const int WCA_ACCENT_POLICY = 19;
    private const int DWM_BB_ENABLE = 0x1;
    private const int DWM_BB_BLURREGION = 0x2;

    /// <summary>Default Blur tint: the mod's 0x3A232323, i.e. #232323 at ~23% opacity.</summary>
    private static readonly Color DefaultBlurTint = Color.FromArgb(0x3A, 0x23, 0x23, 0x23);

    /// <summary>The Files app's Thin Acrylic recipe (tint color at the luminosity opacity): #545454 at 0.64 dark, #D3D3D3 at 0.44 light.</summary>
    private static readonly Color ThinAcrylicDark = Color.FromArgb(0xA3, 0x54, 0x54, 0x54), ThinAcrylicLight = Color.FromArgb(0x70, 0xD3, 0xD3, 0xD3);

    /// <summary>The material last applied to a window; null until the first Apply.</summary>
    private sealed class State { public BackdropMode? Mode; }

    private static readonly ConditionalWeakTable<Window, State> Applied = new();

    /// <summary>The latest Apply for a window whose handle does not exist yet; it runs once, when the handle is created.</summary>
    private sealed class Pending { public BackdropMode Mode; public bool Dark; public Color? Tint; }

    private static readonly ConditionalWeakTable<Window, Pending> Waiting = new();

    private static bool UsesAccentPolicy(BackdropMode? m) => m is BackdropMode.Blur or BackdropMode.ThinAcrylic;

    /// <param name="tint">
    /// Tint color, with its alpha as the tint opacity (like Windows Terminal's "opacity";
    /// 0 = bare material, 255 = solid color). Blur mode passes it to the accent policy. The DWM
    /// system backdrops (Mica, Acrylic, Mica Alt) have no tint control, so there it is painted
    /// as the window's translucent Background over the backdrop. Null = no tint.
    /// </param>
    public static void Apply(Window window, BackdropMode mode, bool dark = true, Color? tint = null)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
        {
            // Handle not created yet: run the latest call once the HWND exists (a window kept hidden can be restyled many times first).
            if (Waiting.TryGetValue(window, out var waiting)) { waiting.Mode = mode; waiting.Dark = dark; waiting.Tint = tint; return; }
            var pending = new Pending { Mode = mode, Dark = dark, Tint = tint };
            Waiting.Add(window, pending);
            window.SourceInitialized += (_, _) => { Waiting.Remove(window); Apply(window, pending.Mode, pending.Dark, pending.Tint); };
            return;
        }

        if (!Applied.TryGetValue(window, out var state))
        {
            state = new State();
            Applied.Add(window, state);

            // WPF must not paint an opaque background into the HWND surface.
            window.Background = Brushes.Transparent;
            HwndSource.FromHwnd(hwnd).CompositionTarget.BackgroundColor = Colors.Transparent;

            // Sheet of glass: the effect covers the whole client area.
            var margins = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref margins);
        }

        var previous = state.Mode;
        state.Mode = mode;

        int darkValue = dark ? 1 : 0;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkValue, sizeof(int));

        // Title bar: never DWM's default, which can follow the system accent color and would not match the window. None
        // paints the window color into it; the see-through materials leave it unfilled so the material shows through.
        // Text follows light/dark.
        int cap = mode == BackdropMode.None && tint is { } pc ? pc.B << 16 | pc.G << 8 | pc.R : unchecked((int)0xFFFFFFFE);
        DwmSetWindowAttribute(hwnd, DWMWA_CAPTION_COLOR, ref cap, sizeof(int));
        int txt = dark ? 0xFFFFFF : 0x000000;
        DwmSetWindowAttribute(hwnd, DWMWA_TEXT_COLOR, ref txt, sizeof(int));

        window.BorderBrush = null;
        window.BorderThickness = default;

        if (mode == BackdropMode.Blur)
        {
            window.Background = Brushes.Transparent; // the accent policy carries the tint
            int auto = DWMSBT_AUTO; // no system material underneath the accent blur
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref auto, sizeof(int));
            SetAccentBlurBehind(hwnd, true, tint ?? DefaultBlurTint);
            return;
        }

        if (mode == BackdropMode.ThinAcrylic)
        {
            // The accent policy carries the Files app's Thin Acrylic base layer; the tint is painted over it like on the system backdrops.
            int auto = DWMSBT_AUTO;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref auto, sizeof(int));
            SetAccentBlurBehind(hwnd, true, dark ? ThinAcrylicDark : ThinAcrylicLight);
            window.Background = tint is { } tt ? new SolidColorBrush(tt) : Brushes.Transparent;
            return;
        }

        // System backdrops: tint = translucent window background drawn over the material.
        window.Background = tint is { } t ? new SolidColorBrush(t) : Brushes.Transparent;
        // Settings changes (tint, color) re-apply the same material many times; DWM is only touched when the material changes,
        // and the accent policy is only cleared when it was set (re-setting a system backdrop type or clearing an accent that
        // is not there can leave the window on a dark fallback surface).
        if (previous == mode) return;
        if (UsesAccentPolicy(previous))
        {
            // Leaving an accent-policy material: drop the system backdrop and the glass frame too, or the new backdrop stays on a flat fallback surface.
            int none = DWMSBT_NONE;
            DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref none, sizeof(int));
            SetAccentBlurBehind(hwnd, false, default);
            var off = new MARGINS();
            DwmExtendFrameIntoClientArea(hwnd, ref off);
            var glass = new MARGINS { Left = -1, Right = -1, Top = -1, Bottom = -1 };
            DwmExtendFrameIntoClientArea(hwnd, ref glass);
        }
        int type = mode switch
        {
            BackdropMode.Mica => DWMSBT_MAINWINDOW,
            BackdropMode.Acrylic => DWMSBT_TRANSIENTWINDOW,
            BackdropMode.MicaAlt => DWMSBT_TABBEDWINDOW,
            _ => DWMSBT_NONE,
        };
        DwmSetWindowAttribute(hwnd, DWMWA_SYSTEMBACKDROP_TYPE, ref type, sizeof(int));
    }

    // Mirrors SetAccentBlurBehind in the Windhawk mod.
    private static void SetAccentBlurBehind(IntPtr hwnd, bool enable, Color tint)
    {
        // Without blur-behind, the extended frame is drawn over the accent blur.
        IntPtr rgn = enable ? CreateRectRgn(0, 0, -1, -1) : IntPtr.Zero;
        var bb = new DWM_BLURBEHIND
        {
            dwFlags = DWM_BB_ENABLE | (enable ? DWM_BB_BLURREGION : 0),
            fEnable = enable,
            hRgnBlur = rgn,
        };
        DwmEnableBlurBehindWindow(hwnd, ref bb);
        if (rgn != IntPtr.Zero) DeleteObject(rgn);

        // Clearing the policy hands control back to the system backdrop.
        // GradientColor is AABBGGRR.
        int abgr = tint.A << 24 | tint.B << 16 | tint.G << 8 | tint.R;
        SetAccent(hwnd, enable ? ACCENT_ENABLE_ACRYLICBLURBEHIND : 0, enable ? abgr : 0);
    }

    private static void SetAccent(IntPtr hwnd, int state, int gradientColor)
    {
        var policy = new ACCENT_POLICY { AccentState = state, GradientColor = gradientColor };
        IntPtr ptr = Marshal.AllocHGlobal(Marshal.SizeOf<ACCENT_POLICY>());
        try
        {
            Marshal.StructureToPtr(policy, ptr, false);
            var data = new WINDOWCOMPOSITIONATTRIBDATA
            {
                Attrib = WCA_ACCENT_POLICY,
                pvData = ptr,
                cbData = (IntPtr)Marshal.SizeOf<ACCENT_POLICY>(),
            };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MARGINS { public int Left, Right, Top, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_BLURBEHIND
    {
        public int dwFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fEnable;
        public IntPtr hRgnBlur;
        [MarshalAs(UnmanagedType.Bool)] public bool fTransitionOnMaximized;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ACCENT_POLICY
    {
        public int AccentState;
        public int AccentFlags;
        public int GradientColor; // AABBGGRR
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWCOMPOSITIONATTRIBDATA
    {
        public int Attrib;
        public IntPtr pvData;
        public IntPtr cbData;
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref MARGINS margins);

    [DllImport("dwmapi.dll")]
    private static extern int DwmEnableBlurBehindWindow(IntPtr hwnd, ref DWM_BLURBEHIND bb);

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WINDOWCOMPOSITIONATTRIBDATA data);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int l, int t, int r, int b);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);
}
