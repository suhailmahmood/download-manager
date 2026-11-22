global using System.Collections.Concurrent;
global using System.Diagnostics;
global using System.Text;
global using static TestData;

/// <summary>The content every test server serves and the checks that compare a download with it.</summary>
static class TestData
{
    /// <summary>Size in MB of a <c>/file</c> download that names no <c>mb</c>.</summary>
    public const int DefaultMb = 8;
    public const long Size = DefaultMb * 1024L * 1024;

    /// <summary>Byte <paramref name="o"/> of version <paramref name="ver"/> of the test file.</summary>
    public static byte B(long o, int ver) => (byte)(((o * 31) ^ (o >> 8) ^ (o >> 17)) + ver * 7);
    public static byte[] Gen(long from, int len, int ver) { var b = new byte[len]; for (int i = 0; i < len; i++) b[i] = B(from + i, ver); return b; }

    /// <summary>Plain content of HLS segment <paramref name="i"/>.</summary>
    public static byte[] HlsPlain(int i) => Gen(i * 1_000_003L, 300_000 + i * 1000, 1);
    /// <summary>Plain content of segment <paramref name="i"/> of the resumable HLS variant <paramref name="v"/>.</summary>
    public static byte[] RhlsPlain(string v, int i) => v == "other" ? Gen(i * 1_000_003L, 200_000, 2) : HlsPlain(i);
    /// <summary>Content of a resumable DASH file: <c>init-v.mp4</c>, <c>init-a.mp4</c>, <c>v-007.m4s</c>, <c>a-007.m4s</c>.</summary>
    public static byte[] RdashPlain(string name) => name.StartsWith("init")
        ? Gen(name.Length * 7L + name[5], 1000, 3)
        : Gen(int.Parse(name[2..^4]) * 1_000_003L, name[0] == 'v' ? 150_000 : 40_000, name[0] == 'v' ? 3 : 4);

    /// <summary>True when <paramref name="path"/> holds exactly the first <paramref name="len"/> bytes of version <paramref name="v"/>.</summary>
    public static bool Verify(string? path, long len, int v = 1)
    {
        if (path == null || !File.Exists(path) || new FileInfo(path).Length != len) return false;
        using var f = File.OpenRead(path);
        var buf = new byte[1 << 20]; long off = 0; int n;
        while ((n = f.Read(buf, 0, buf.Length)) > 0)
        {
            for (int i = 0; i < n; i++) if (buf[i] != B(off + i, v)) return false;
            off += n;
        }
        return off == len;
    }

    /// <summary>Polls <paramref name="cond"/> until it holds (true) or <paramref name="ms"/> have passed (false).</summary>
    public static async Task<bool> Until(Func<bool> cond, int ms = 15000, int pollMs = 10)
    {
        var sw = Stopwatch.StartNew();
        while (!cond()) { if (sw.ElapsedMilliseconds > ms) return false; await Task.Delay(pollMs); }
        return true;
    }

    /// <summary>Runs <paramref name="f"/> with an empty PATH, so that no ffmpeg is found there. PATH is process-wide: only exclusive groups may call this.</summary>
    public static async Task WithoutPath(Func<Task> f)
    {
        var oldPath = Environment.GetEnvironmentVariable("PATH");
        Environment.SetEnvironmentVariable("PATH", "");
        try { await f(); } finally { Environment.SetEnvironmentVariable("PATH", oldPath); }
    }

    /// <summary>Starts <paramref name="j"/> and stops it once it has <paramref name="fraction"/> of the file (or has ended).</summary>
    public static async Task<DownloadJob> StopAt(DownloadJob j, double fraction = 0.3)
    {
        var t = j.Start();
        while (j.Fraction < fraction && !t.IsCompleted) await Task.Delay(10);
        j.Stop(); await t;
        return j;
    }

    /// <summary>The rate at which <paramref name="j"/> takes in bytes over <paramref name="secs"/> seconds, in MB/s (what the client read, not what the server's socket buffers swallowed).</summary>
    public static async Task<double> Mbps(DownloadJob j, double secs)
    {
        long s0 = j.Downloaded; var sw = Stopwatch.StartNew();
        await Task.Delay(TimeSpan.FromSeconds(secs));
        return (j.Downloaded - s0) / sw.Elapsed.TotalSeconds / 1048576;
    }
}
