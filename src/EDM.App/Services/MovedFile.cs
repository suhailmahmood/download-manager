using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace EDM.App.Services;

/// <summary>
/// Finds where Explorer put a file that was dragged out of EDM. Explorer does the move and does not say where to.
/// A move on the same drive keeps the file's NTFS id, so the file is opened by that id and asked for its path. A move
/// to another drive is a copy and a delete (new id), so the folder shown by the Explorer window or the desktop under
/// the drop point is searched instead, including its immediate subfolders (a drop on a folder icon).
/// </summary>
public sealed class MovedFile
{
    readonly string _oldPath;
    readonly ulong _id;
    readonly string? _volumeRoot;

    MovedFile(string path, ulong id, string? root) { _oldPath = path; _id = id; _volumeRoot = root; }

    /// <summary>Records the file's identity before the drag.</summary>
    public static MovedFile Before(string path)
    {
        ulong id = 0;
        try
        {
            using var h = CreateFile(path, 0, Share, 0, 3 /* OPEN_EXISTING */, BackupSemantics, 0);
            if (!h.IsInvalid && GetFileInformationByHandle(h, out var info)) id = ((ulong)info.IndexHigh << 32) | info.IndexLow;
        }
        catch { }
        return new MovedFile(path, id, Path.GetPathRoot(Path.GetFullPath(path)));
    }

    /// <summary>
    /// Where the file is now, or null when it is still in place or cannot be found (moved somewhere unknown, or to
    /// the Recycle Bin). <paramref name="dropWindow"/> is the top-level window under the drop point.
    /// </summary>
    public string? After(nint dropWindow)
    {
        if (File.Exists(_oldPath)) return null;
        var byId = ById();
        if (byId != null) return IsRecycled(byId) ? null : byId;
        var name = Path.GetFileName(_oldPath);
        foreach (var dir in DropFolders(dropWindow))
        {
            var p = Path.Combine(dir, name);
            if (File.Exists(p)) return p;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir).Take(500))
                    if (File.Exists(p = Path.Combine(sub, name))) return p;
            }
            catch { }
        }
        return null;
    }

    static bool IsRecycled(string p) => p.Contains(@"\$Recycle.Bin\", StringComparison.OrdinalIgnoreCase);

    string? ById()
    {
        if (_id == 0 || _volumeRoot == null) return null;
        try
        {
            using var vol = CreateFile(_volumeRoot, 0, Share, 0, 3, BackupSemantics, 0);
            if (vol.IsInvalid) return null;
            var d = new FileIdDescriptor { Size = (uint)Marshal.SizeOf<FileIdDescriptor>(), Type = 0, FileId = (long)_id };
            using var h = OpenFileById(vol, ref d, 0, Share, 0, BackupSemantics);
            if (h.IsInvalid) return null;
            var sb = new StringBuilder(1024);
            int n = GetFinalPathNameByHandle(h, sb, sb.Capacity, 0);
            if (n <= 0 || n >= sb.Capacity) return null;
            var p = sb.ToString();
            if (p.StartsWith(@"\\?\UNC\")) p = @"\\" + p[8..];
            else if (p.StartsWith(@"\\?\")) p = p[4..];
            return File.Exists(p) ? p : null;
        }
        catch { return null; }
    }

    /// <summary>The folders the window under the drop point shows: the desktop, or every tab of an Explorer window.</summary>
    static IEnumerable<string> DropFolders(nint root)
    {
        var found = new List<string>();
        if (root == 0) return found;
        var cls = new StringBuilder(64);
        GetClassName(root, cls, cls.Capacity);
        if (cls.ToString() is "Progman" or "WorkerW")
        {
            found.Add(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
            found.Add(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory));
            return found;
        }
        try
        {
            var t = Type.GetTypeFromProgID("Shell.Application");
            if (t == null) return found;
            dynamic shell = Activator.CreateInstance(t)!;
            foreach (dynamic w in shell.Windows())
            {
                try
                {
                    if ((nint)(long)w.HWND != root) continue;
                    string? path = w.Document?.Folder?.Self?.Path;
                    if (!string.IsNullOrEmpty(path) && Directory.Exists(path)) found.Add(path);
                }
                catch { }
            }
        }
        catch { }
        return found;
    }

    // ------------------------------------------------------------- native
    const uint Share = 7; // read, write, delete
    const uint BackupSemantics = 0x02000000; // needed to open folders and volume roots

    [StructLayout(LayoutKind.Sequential)]
    struct ByHandleFileInformation
    {
        public uint Attributes, CreateLow, CreateHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerial, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
    }

    /// <summary>FILE_ID_DESCRIPTOR with the 64-bit id; the union is 16 bytes wide (GUID / FILE_ID_128).</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct FileIdDescriptor { public uint Size; public int Type; public long FileId; public long Rest; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle h, out ByHandleFileInformation info);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern SafeFileHandle OpenFileById(SafeFileHandle volumeHint, ref FileIdDescriptor id, uint access, uint share, nint security, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern int GetFinalPathNameByHandle(SafeFileHandle h, StringBuilder path, int size, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(nint hwnd, StringBuilder name, int size);
}
