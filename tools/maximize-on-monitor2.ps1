# Moves the main window of a running process to the secondary monitor and maximizes it.
#   tools/maximize-on-monitor2.ps1 -ProcessId <pid>
# Waits up to 15 s for the process to show a window. Windows itself says which monitor is not the primary one, so nothing
# here depends on the monitor layout. Prints "OK" or the reason it could not.
param([Parameter(Mandatory)][int]$ProcessId)
$ErrorActionPreference = 'Stop'

Add-Type @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class SecondaryMonitor
{
    delegate bool WinProc(IntPtr h, IntPtr l);
    delegate bool MonProc(IntPtr m, IntPtr dc, ref Rect r, IntPtr d);
    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int L, T, R, B; }
    [StructLayout(LayoutKind.Sequential)] struct MonInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32")] static extern bool EnumWindows(WinProc p, IntPtr l);
    [DllImport("user32")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonProc p, IntPtr d);
    [DllImport("user32")] static extern bool GetMonitorInfo(IntPtr m, ref MonInfo i);
    [DllImport("user32")] static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int w, int ht, uint flags);
    [DllImport("user32")] static extern IntPtr SetThreadDpiAwarenessContext(IntPtr c);

    // The work area (the monitor minus the taskbar) of the first monitor that is not the primary one, in physical pixels.
    public static Rect? WorkArea()
    {
        SetThreadDpiAwarenessContext((IntPtr)(-4)); // per-monitor aware: every rectangle is in physical pixels
        Rect? found = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr m, IntPtr dc, ref Rect r, IntPtr d) =>
        {
            var i = new MonInfo { Size = Marshal.SizeOf(typeof(MonInfo)) };
            if (GetMonitorInfo(m, ref i) && (i.Flags & 1) == 0 && found == null) found = i.Work;
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // The process's main window: visible, top-level, unowned, with a title.
    public static IntPtr MainWindow(int pid)
    {
        var hit = IntPtr.Zero;
        EnumWindows((h, l) =>
        {
            int p; GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h) && GetWindow(h, 4) == IntPtr.Zero && GetWindowTextLength(h) > 0) { hit = h; return false; }
            return true;
        }, IntPtr.Zero);
        return hit;
    }

    public static void MaximizeOn(IntPtr h, Rect work)
    {
        SetThreadDpiAwarenessContext((IntPtr)(-4));
        ShowWindow(h, 9); // restore first: a maximized window does not move
        SetWindowPos(h, IntPtr.Zero, work.L + 50, work.T + 50, (work.R - work.L) / 2, (work.B - work.T) / 2, 0x0014); // no z-order change, no activation
        ShowWindow(h, 3); // maximize on the monitor the window is now on
    }
}
'@

$work = [SecondaryMonitor]::WorkArea()
if ($null -eq $work) { 'no secondary monitor'; exit 1 }
$end = (Get-Date).AddSeconds(15)
do {
    $h = [SecondaryMonitor]::MainWindow($ProcessId)
    if ($h -ne [IntPtr]::Zero) { [SecondaryMonitor]::MaximizeOn($h, $work); 'OK'; exit 0 }
    Start-Sleep -Milliseconds 200
} while ((Get-Date) -lt $end)
"process $ProcessId shows no window"; exit 1
