using System.Runtime.InteropServices;
using WinForms = System.Windows.Forms;

namespace EDM.App.Services;

/// <summary>
/// The tray icon's right-click menu as a native Win32 popup menu, so Windows draws it (the look of the menus of other tray apps),
/// not WinForms. An item with empty text is a separator.
/// </summary>
public static class TrayMenu
{
    public readonly record struct Item(string Text, Action? Click = null, bool Enabled = true);

    const uint MF_GRAYED = 0x1, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 0x2, TPM_RETURNCMD = 0x100;
    const uint WM_NULL = 0;
    const int ForceDark = 2, ForceLight = 3;

    static WinForms.NativeWindow? _owner;

    /// <summary>Shows the menu at the mouse and, once it closes, runs the chosen item. Dark or light follows the app's theme.</summary>
    public static void Show(IReadOnlyList<Item> items, bool dark)
    {
        // A popup menu needs a window of ours to own it, in the foreground, or it will not close when the user clicks elsewhere.
        if (_owner == null)
        {
            _owner = new WinForms.NativeWindow();
            _owner.CreateHandle(new WinForms.CreateParams { Caption = "EDM tray menu" });
        }
        var hwnd = _owner.Handle;
        // Windows themes menus per process through two undocumented uxtheme exports (ordinals 135 and 136).
        try { SetPreferredAppMode(dark ? ForceDark : ForceLight); FlushMenuThemes(); } catch { }

        var menu = CreatePopupMenu();
        Action? chosen = null;
        try
        {
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                if (it.Text.Length == 0) AppendMenuW(menu, MF_SEPARATOR, UIntPtr.Zero, null);
                else AppendMenuW(menu, it.Enabled ? 0 : MF_GRAYED, (UIntPtr)(i + 1), it.Text);
            }
            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            int cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.X, pt.Y, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, WM_NULL, UIntPtr.Zero, IntPtr.Zero);
            if (cmd > 0) chosen = items[cmd - 1].Click;
        }
        finally { DestroyMenu(menu); }
        chosen?.Invoke();
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }

    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr hMenu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenuW(IntPtr hMenu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr hMenu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PostMessageW(IntPtr hwnd, uint msg, UIntPtr wParam, IntPtr lParam);
    [DllImport("uxtheme.dll", EntryPoint = "#135")] static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] static extern void FlushMenuThemes();
}
