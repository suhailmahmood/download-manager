using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;

namespace EDM.ExternalTools;

/// <summary>
/// Downloads and updates yt-dlp, ffmpeg and deno into the app's own tools folder, so the user need not hunt for them.
/// Sources are the official yt-dlp and deno releases and the yt-dlp project's ffmpeg builds on GitHub; every download is checked
/// against the SHA-256 the release publishes before it replaces anything.
/// </summary>
public static class ToolInstaller
{
    const string YtDlpRelease = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    const string FfmpegRelease = "https://github.com/yt-dlp/FFmpeg-Builds/releases/latest/download/";
    const string FfmpegZip = "ffmpeg-master-latest-win64-gpl.zip";

    /// <summary>No overall timeout, because a tool download can take minutes: small lookups go through <see cref="GetTextAsync"/>, downloads through <see cref="DownloadAsync"/>, each with its own limit.</summary>
    static readonly HttpClient Http = CreateClient();
    static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("EasyDownloadManager");
        return c;
    }

    /// <summary>Time allowed for a small lookup (feed, checksums) and for any read of a download that brings no bytes.</summary>
    static readonly TimeSpan NetTimeout = TimeSpan.FromSeconds(20);

    static async Task<string> GetTextAsync(string url, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(NetTimeout);
        try { return await Http.GetStringAsync(url, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"no answer from {new Uri(url).Host} within {NetTimeout.TotalSeconds:0} s"); }
    }

    /// <summary>EDM's own copies live here, in <see cref="AppConfig.Dir"/>.</summary>
    public static string Dir => Path.Combine(AppConfig.Dir, "tools");
    public static string YtDlpExe => Path.Combine(Dir, "yt-dlp.exe");
    public static string FfmpegExe => Path.Combine(Dir, "ffmpeg.exe");
    public static string DenoExe => Path.Combine(Dir, "deno.exe");

    /// <summary>The version a program reports (yt-dlp prints a date such as 2026.10.21), or null.</summary>
    public static async Task<string?> VersionOfAsync(string exe, string arg = "--version")
    {
        try
        {
            var psi = new ProcessStartInfo(exe, arg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p == null) return null;
            using var cts = new CancellationTokenSource(60000); // a first run after boot is scanned by antivirus: ffmpeg is 160 MB
            try
            {
                var err = p.StandardError.ReadToEndAsync(cts.Token); // drain so a chatty stderr cannot block the child
                var first = (await p.StandardOutput.ReadToEndAsync(cts.Token).ConfigureAwait(false)).Split('\n')[0].Trim();
                await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                try { await err.ConfigureAwait(false); } catch { }
                return first.Length == 0 ? null : first;
            }
            catch { try { p.Kill(true); } catch { } return null; }
        }
        catch { return null; }
    }

    static readonly Dictionary<string, string?> HaveCache = new();

    /// <summary>A tool's version via <paramref name="probe"/>, remembered per file (path, size, time) so each file is run once; failures are not remembered.</summary>
    public static async Task<string?> CachedVersionAsync(string path, Func<string, Task<string?>> probe)
    {
        string key;
        try { var fi = new FileInfo(path); key = $"{path}|{fi.Length}|{fi.LastWriteTimeUtc.Ticks}"; } catch { return await probe(path).ConfigureAwait(false); }
        lock (HaveCache) if (HaveCache.TryGetValue(key, out var v)) return v;
        var have = await probe(path).ConfigureAwait(false);
        if (have != null) lock (HaveCache) HaveCache[key] = have;
        return have;
    }

    /// <summary>Runs the tools once in the background so the first visit to Settings finds their versions already known.</summary>
    public static void Prewarm()
    {
        Task.Run(async () =>
        {
            foreach (var (exe, probe) in new (string?, Func<string, Task<string?>>)[]
            {
                (File.Exists(FfmpegExe) ? FfmpegExe : Tools.FindOnPath("ffmpeg.exe"), FfmpegVersionAsync),
                (File.Exists(YtDlpExe) ? YtDlpExe : Tools.FindOnPath("yt-dlp.exe"), e => VersionOfAsync(e)),
                (File.Exists(DenoExe) ? DenoExe : Tools.FindOnPath("deno.exe"), DenoVersionAsync),
            })
                if (exe != null) try { await CachedVersionAsync(exe, probe).ConfigureAwait(false); } catch { }
        });
    }

    // The banner of a yt-dlp build carries the date of ffmpeg's last source commit, which can be a day older than the build itself,
    // so an ffmpeg that EDM installed is versioned by the build date recorded at install time (valid only while the file is unchanged).
    static string BuildNote(string exe) => exe + ".build";

    static string? RecordedBuild(string exe)
    {
        try
        {
            var parts = File.ReadAllText(BuildNote(exe)).Trim().Split('|');
            return parts.Length == 2 && long.TryParse(parts[1], out var len) && len == new FileInfo(exe).Length ? parts[0] : null;
        }
        catch { return null; }
    }

    /// <summary>ffmpeg's build date as yyyy.MM.dd: the one recorded when EDM installed it, else read from its -version banner (the yt-dlp builds end the version in -yyyyMMdd), or null when the banner has no build date.</summary>
    public static async Task<string?> FfmpegVersionAsync(string exe)
    {
        if (RecordedBuild(exe) is { } built) return built;
        var banner = await VersionOfAsync(exe, "-version").ConfigureAwait(false);
        var m = banner == null ? null : System.Text.RegularExpressions.Regex.Match(banner, @"-(\d{4})(\d{2})(\d{2})\b");
        if (m is { Success: true }) return $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}";
        // gyan.dev style: 2025-01-27-git-abcdef
        m = banner == null ? null : System.Text.RegularExpressions.Regex.Match(banner, @"\b(\d{4})-(\d{2})-(\d{2})-git");
        if (m is { Success: true }) return $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}";
        return null; // no build date in the banner (release builds): unknown, never the file's mtime, which a copy resets
    }

    // The GitHub API allows only 60 anonymous calls an hour, which version checks on every Settings visit would burn through.
    // The release page redirect and the releases feed are plain web pages without that limit.
    // No overall timeout: the client's own would end as a cancellation, which callers take for the user's; RedirectOfAsync sets the limit.
    static readonly HttpClient NoRedirect = CreateNoRedirectClient();
    static HttpClient CreateNoRedirectClient()
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("EasyDownloadManager");
        return c;
    }

    /// <summary>Where <paramref name="url"/> redirects to, or null. No answer within <see cref="NetTimeout"/> fails with <see cref="TimeoutException"/>.</summary>
    static async Task<Uri?> RedirectOfAsync(string url, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(NetTimeout);
        try
        {
            using var resp = await NoRedirect.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return resp.Headers.Location;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new TimeoutException($"no answer from {new Uri(url).Host} within {NetTimeout.TotalSeconds:0} s"); }
    }

    /// <summary>Date of the newest yt-dlp ffmpeg build as yyyy.MM.dd (UTC), from the releases feed.</summary>
    public static async Task<string> LatestFfmpegAsync(CancellationToken ct)
    {
        var xml = await GetTextAsync("https://github.com/yt-dlp/FFmpeg-Builds/releases.atom", ct).ConfigureAwait(false);
        var m = System.Text.RegularExpressions.Regex.Match(xml, @"<entry>\s*<id>[^<]*</id>\s*<updated>(\d{4})-(\d{2})-(\d{2})T");
        if (!m.Success) throw new InvalidOperationException("no build date in the releases feed");
        return $"{m.Groups[1].Value}.{m.Groups[2].Value}.{m.Groups[3].Value}";
    }

    /// <summary>Newest yt-dlp release tag, for example "2026.10.21": the last part of where /releases/latest redirects.</summary>
    public static async Task<string> LatestYtDlpAsync(CancellationToken ct)
    {
        var to = await RedirectOfAsync("https://github.com/yt-dlp/yt-dlp/releases/latest", ct).ConfigureAwait(false);
        var tag = to?.Segments.LastOrDefault()?.Trim('/');
        return string.IsNullOrEmpty(tag) ? throw new InvalidOperationException("no version in the release redirect") : tag;
    }

    static bool IsLinkOrStub(string path)
    {
        var fi = new FileInfo(path);
        return fi.Exists && (fi.Attributes.HasFlag(FileAttributes.ReparsePoint) || fi.Length < 1_000_000);
    }

    /// <summary>Refuses targets that belong to a package manager: a link, a small launcher stub, or a scoop/choco/winget/pip folder.</summary>
    static void CheckTarget(string target)
    {
        var dir = (Path.GetDirectoryName(Path.GetFullPath(target)) ?? "") + "\\";
        bool pip = dir.Contains("\\Scripts\\", StringComparison.OrdinalIgnoreCase) && dir.Contains("python", StringComparison.OrdinalIgnoreCase);
        if (IsLinkOrStub(target) || pip || new[] { "\\scoop\\", "\\chocolatey\\", "\\WinGet\\" }.Any(m => dir.Contains(m, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"{target} is managed by a package manager (link, launcher or package folder); update it with that tool instead");
    }

    /// <summary>Installs the newest yt-dlp.exe over <paramref name="target"/> (default: EDM's tools folder) and returns its path.</summary>
    public static async Task<string> InstallYtDlpAsync(IProgress<double>? progress, CancellationToken ct, string? target = null)
    {
        target ??= YtDlpExe;
        CheckTarget(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var sums = await GetTextAsync(YtDlpRelease + "SHA2-256SUMS", ct).ConfigureAwait(false);
        var expect = HashFor(sums, "yt-dlp.exe");
        var part = target + ".part";
        try
        {
            await DownloadAsync(YtDlpRelease + "yt-dlp.exe", part, progress, ct).ConfigureAwait(false);
            Verify(part, expect);
            if (await VersionOfAsync(part).ConfigureAwait(false) == null) throw new InvalidOperationException("the downloaded yt-dlp does not run");
            File.Move(part, target, overwrite: true);
        }
        finally { try { File.Delete(part); } catch { } }
        return target;
    }

    /// <summary>Installs the newest ffmpeg.exe over <paramref name="target"/> (default: EDM's tools folder) and returns its path.
    /// ffprobe.exe goes beside it when that folder is EDM's own or already has one.</summary>
    public static async Task<string> InstallFfmpegAsync(IProgress<double>? progress, CancellationToken ct, string? target = null)
    {
        target ??= FfmpegExe;
        CheckTarget(target);
        var dir = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(dir);
        var built = await LatestFfmpegAsync(ct).ConfigureAwait(false); // the build date this download is recorded under
        var sums = await GetTextAsync(FfmpegRelease + "checksums.sha256", ct).ConfigureAwait(false);
        var expect = HashFor(sums, FfmpegZip);
        var zip = Path.Combine(dir, FfmpegZip + ".part");
        try
        {
            await DownloadAsync(FfmpegRelease + FfmpegZip, zip, progress, ct).ConfigureAwait(false);
            Verify(zip, expect);
            // "latest" is a rolling release: if a newer build was published while downloading, the zip may be the newer one
            if (await LatestFfmpegAsync(ct).ConfigureAwait(false) != built) throw new InvalidOperationException("a new ffmpeg build was published during the download, try again");
            using var za = ZipFile.OpenRead(zip);
            foreach (var name in new[] { Path.GetFileName(target), "ffprobe.exe" })
            {
                if (name == "ffprobe.exe" && dir != Dir && (!File.Exists(Path.Combine(dir, name)) || IsLinkOrStub(Path.Combine(dir, name)))) continue; // never replace a shim or link
                var inZip = name == "ffprobe.exe" ? name : "ffmpeg.exe";
                // only these two entries are read, and they are written under fixed names: nothing in the archive picks a path
                var entry = za.Entries.FirstOrDefault(e => e.FullName.EndsWith("/bin/" + inZip, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(inZip + " is not in the download");
                var tmp = Path.Combine(dir, name + ".part");
                try
                {
                    await using (var src = entry.Open())
                    await using (var dst = File.Create(tmp)) await src.CopyToAsync(dst, ct).ConfigureAwait(false);
                    File.Move(tmp, Path.Combine(dir, name), overwrite: true);
                }
                finally { try { File.Delete(tmp); } catch { } }
                if (name != "ffprobe.exe") File.WriteAllText(BuildNote(target), built + "|" + new FileInfo(target).Length);
            }
        }
        finally { try { File.Delete(zip); } catch { } }
        return target;
    }

    const string DenoZipUrl = "https://github.com/denoland/deno/releases/latest/download/deno-x86_64-pc-windows-msvc.zip";

    /// <summary>deno's own version as "2.5.0" (its banner reads "deno 2.5.0 (stable, release, ...)"), or null.</summary>
    public static async Task<string?> DenoVersionAsync(string exe)
    {
        var banner = await VersionOfAsync(exe).ConfigureAwait(false);
        var m = banner == null ? null : System.Text.RegularExpressions.Regex.Match(banner, @"^deno (\d+(?:\.\d+)+)");
        return m is { Success: true } ? m.Groups[1].Value : null;
    }

    /// <summary>Newest deno release, for example "2.5.0": the last part of where /releases/latest redirects, without the leading v.</summary>
    public static async Task<string> LatestDenoAsync(CancellationToken ct)
    {
        var to = await RedirectOfAsync("https://github.com/denoland/deno/releases/latest", ct).ConfigureAwait(false);
        var tag = to?.Segments.LastOrDefault()?.Trim('/').TrimStart('v');
        return string.IsNullOrEmpty(tag) ? throw new InvalidOperationException("no version in the release redirect") : tag;
    }

    /// <summary>Installs the newest deno.exe over <paramref name="target"/> (default: EDM's tools folder) and returns its path.</summary>
    public static async Task<string> InstallDenoAsync(IProgress<double>? progress, CancellationToken ct, string? target = null)
    {
        target ??= DenoExe;
        CheckTarget(target);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var sum = await GetTextAsync(DenoZipUrl + ".sha256sum", ct).ConfigureAwait(false);
        var hex = System.Text.RegularExpressions.Regex.Match(sum, @"\b[0-9A-Fa-f]{64}\b");
        if (!hex.Success) throw new InvalidOperationException("the deno release has no checksum");
        var zip = target + ".zip.part";
        var tmp = target + ".part";
        try
        {
            await DownloadAsync(DenoZipUrl, zip, progress, ct).ConfigureAwait(false);
            Verify(zip, hex.Value);
            using var za = ZipFile.OpenRead(zip);
            var entry = za.GetEntry("deno.exe") ?? throw new InvalidOperationException("deno.exe is not in the download");
            await using (var src = entry.Open())
            await using (var dst = File.Create(tmp)) await src.CopyToAsync(dst, ct).ConfigureAwait(false);
            if (await VersionOfAsync(tmp).ConfigureAwait(false) == null) throw new InvalidOperationException("the downloaded deno does not run");
            File.Move(tmp, target, overwrite: true);
        }
        finally { try { File.Delete(zip); } catch { } try { File.Delete(tmp); } catch { } }
        return target;
    }

    static string HashFor(string sums, string file)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == file) return parts[0];
        }
        throw new InvalidOperationException("the release has no checksum for " + file);
    }

    static void Verify(string path, string expectedHex)
    {
        using var f = File.OpenRead(path);
        var got = Convert.ToHexString(SHA256.HashData(f));
        if (!got.Equals(expectedHex, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("the download is corrupt (checksum mismatch), nothing was installed");
    }

    static readonly AsyncLocal<Func<CancellationToken, Task>?> GateSlot = new();

    /// <summary>
    /// Awaited before each chunk of an install download in the current async flow, so a background install can hold still
    /// (for example while user downloads run). Null = no pause. Set it in the async method that starts the install.
    /// </summary>
    public static Func<CancellationToken, Task>? Gate { get => GateSlot.Value; set => GateSlot.Value = value; }

    static long _received;
    /// <summary>Bytes every tool download in this process has received so far; the status bar's speed graph counts them with the user's downloads.</summary>
    public static long Received => Interlocked.Read(ref _received);

    /// <summary>Downloads <paramref name="url"/> to <paramref name="dest"/>. Waiting for the headers or for any read longer than <see cref="NetTimeout"/> fails with <see cref="TimeoutException"/>; time spent held by <see cref="Gate"/> does not count.</summary>
    static async Task DownloadAsync(string url, string dest, IProgress<double>? progress, CancellationToken ct)
    {
        using var watch = new StallWatch(ct, NetTimeout);
        try
        {
            watch.Arm();
            using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, watch.Token).ConfigureAwait(false);
            watch.Disarm();
            resp.EnsureSuccessStatusCode();
            var total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = File.Create(dest);
            var buf = new byte[81920];
            long done = 0;
            var gate = Gate;
            while (true)
            {
                watch.Arm();
                int n = await src.ReadAsync(buf, watch.Token).ConfigureAwait(false);
                watch.Disarm();
                if (n == 0) break;
                if (gate != null) await gate(ct).ConfigureAwait(false);
                await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                done += n;
                Interlocked.Add(ref _received, n);
                if (total > 0) progress?.Report((double)done / total);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"the download from {new Uri(url).Host} stopped for {NetTimeout.TotalSeconds:0} s");
        }
    }
}
