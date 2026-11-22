using System.Runtime.InteropServices;
using System.Text;

namespace EDM.Downloads;

/// <summary>
/// Protects passwords and cookies kept in jobs.json with Windows DPAPI (CryptProtectData, current user): only this
/// Windows account on this PC can read them back. A copy of the file on another PC or account is useless.
/// </summary>
static class Secret
{
    const string Prefix = "dpapi:";

    /// <summary>DPAPI calls made so far (encrypt and decrypt). Tests read it to check that work is skipped.</summary>
    internal static int Calls;

    /// <summary>True for a value produced by <see cref="Seal"/>.</summary>
    public static bool IsSealed([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? s) => s != null && s.StartsWith(Prefix, StringComparison.Ordinal);

    [StructLayout(LayoutKind.Sequential)]
    struct Blob { public int Size; public IntPtr Data; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref Blob inp, string? desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob outp);
    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref Blob inp, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, out Blob outp);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr p);

    static byte[]? Run(byte[] data, bool protect)
    {
        Interlocked.Increment(ref Calls);
        var h = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            var i = new Blob { Size = data.Length, Data = h.AddrOfPinnedObject() };
            var ok = protect ? CryptProtectData(ref i, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var o)
                             : CryptUnprotectData(ref i, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out o);
            if (!ok) return null;
            var res = new byte[o.Size];
            Marshal.Copy(o.Data, res, 0, o.Size);
            LocalFree(o.Data);
            return res;
        }
        finally { h.Free(); }
    }

    /// <summary>Encrypted text for the file. Without DPAPI (not Windows) the value is returned as is.</summary>
    public static string? Seal(string? s)
    {
        if (string.IsNullOrEmpty(s) || IsSealed(s) || !OperatingSystem.IsWindows()) return s;
        var r = Run(Encoding.UTF8.GetBytes(s), true);
        return r == null ? s : Prefix + Convert.ToBase64String(r);
    }

    /// <summary>Plain text again. A value that cannot be decrypted (other account or PC) comes back empty, so the login is asked for again.</summary>
    public static string? Open(string? s)
    {
        if (!IsSealed(s)) return s;
        try { var r = Run(Convert.FromBase64String(s[Prefix.Length..]), false); return r == null ? "" : Encoding.UTF8.GetString(r); }
        catch { return ""; }
    }
}
