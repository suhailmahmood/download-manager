using System.Runtime.InteropServices;

namespace EDM.App.Services;

/// <summary>
/// Gives memory back to Windows while EDM sits in the tray. Nothing is drawn then, so the UI's caches and the garbage
/// left by the last session are not needed: a compacting collection returns the free managed heap, and emptying the
/// working set lets Windows reuse pages that would only be touched again when the window is shown. Downloads keep running;
/// the pages they use come back as soon as they are touched.
/// </summary>
static class MemoryTrim
{
    public static void Now()
    {
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
        }
        catch { }
    }

    [DllImport("kernel32.dll")] static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] static extern bool SetProcessWorkingSetSize(nint process, nint min, nint max);
}
