using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace EDM.Transfers;

/// <summary>
/// NTFS zero-fills everything between the old valid-data length and the offset of a write that lands past it.
/// With several connections writing different regions of one preallocated file, the first write to a far region
/// of a big file would stall while Windows writes gigabytes of zeroes (measured: 46 s for 7 GB on NTFS).
/// Marking the file sparse removes the stall; this writes in place and needs no per-connection temp files.
/// </summary>
static class Sparse
{
    const uint FSCTL_SET_SPARSE = 0x000900C4;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, ref byte inBuf, int inSize,
        IntPtr outBuf, int outSize, out int returned, IntPtr overlapped);

    /// <summary>Best effort: returns false on non-NTFS volumes or non-Windows.</summary>
    public static bool Set(string path, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            return Set(fs.SafeFileHandle, sparse);
        }
        catch { return false; }
    }

    /// <summary>Best effort on a handle opened for writing: returns false on non-NTFS volumes or non-Windows.</summary>
    public static bool Set(SafeFileHandle handle, bool sparse)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            byte flag = sparse ? (byte)1 : (byte)0;
            return DeviceIoControl(handle, FSCTL_SET_SPARSE, ref flag, 1, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
        catch { return false; }
    }
}
