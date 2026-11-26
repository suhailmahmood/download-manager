using System.Text.Json;

namespace EDM.Settings;

/// <summary>
/// Optional isolated instance, picked by the EDM_INSTANCE environment variable (lowercase letters, digits, underscore).
/// A named instance has its own pipe, mutexes, data folder (%LOCALAPPDATA%\EDM-name) and native-host name (edm_host_name),
/// so a throwaway engine can run beside the real one. Unset means the normal instance; an invalid value exits with an error.
/// </summary>
public static class Instance
{
    static string? _name;
    public static string Name => _name ??= Read();
    /// <summary>"" for the normal instance, else "-name".</summary>
    public static string Suffix => Name.Length == 0 ? "" : "-" + Name;

    /// <summary>The raw EDM_INSTANCE value if it is invalid (so a GUI can show it), else null. Never exits.</summary>
    public static string? InvalidValue()
    {
        var v = RawValue();
        return IsValid(v) ? null : v;
    }

    /// <summary>EDM_INSTANCE trimmed and lowercased; "" when unset.</summary>
    static string RawValue() => (Environment.GetEnvironmentVariable("EDM_INSTANCE") ?? "").Trim().ToLowerInvariant();

    static bool IsValid(string v) => v.Length == 0 || v.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');

    static string Read()
    {
        var v = RawValue();
        if (v.Length == 0) return "";
        if (!IsValid(v))
        {
            // never fall back to the real instance: an isolated run that silently used real data is the worst outcome
            Console.Error.WriteLine($"error: invalid EDM_INSTANCE '{v}' (use lowercase letters, digits and underscore only)");
            Environment.Exit(2);
        }
        return v;
    }
}

public sealed class AppConfig
{
    public const int MaxConnectionsLimit = 64;
    public const int MaxJobsLimit = 32;

    // Every numeric or choice setting normalizes itself on assignment, so Load, IPC, the CLI and the Settings window share one set of rules.
    int _connections = 16, _maxJobs = 4, _speedLimit;
    // never changed in place: a change builds a new dictionary and swaps it in, so job threads can read it without a lock
    volatile Dictionary<string, int> _hostConnections = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Parallel connections per download (IDM default is 8, its max is 32).</summary>
    public int Connections { get => _connections; set => _connections = Clamp(value); }

    public string DownloadDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>Per-host override, same idea as IDM's HKCU\Software\DownloadManager\MCN\&lt;host&gt;. Values below 1 are dropped.</summary>
    /// <remarks>Read-only: change it with <see cref="Apply"/>, which swaps in a new copy.</remarks>
    public IReadOnlyDictionary<string, int> HostConnections
    {
        get => _hostConnections;
        set => _hostConnections = WithHosts(new(StringComparer.OrdinalIgnoreCase), value ?? new Dictionary<string, int>());
    }

    /// <summary>A copy of <paramref name="from"/> with the changes applied (n &lt;= 0 removes the host).</summary>
    static Dictionary<string, int> WithHosts(Dictionary<string, int> from, IEnumerable<KeyValuePair<string, int>> changes)
    {
        var d = new Dictionary<string, int>(from, StringComparer.OrdinalIgnoreCase);
        foreach (var (h, n) in changes) if (n > 0) d[h] = Clamp(n); else d.Remove(h);
        return d;
    }

    /// <summary>How many downloads run at once; the rest wait in the queue.</summary>
    public int MaxConcurrentJobs { get => _maxJobs; set => _maxJobs = Math.Clamp(value, 1, MaxJobsLimit); }

    /// <summary>Global speed limit across all downloads in KB/s. 0 = unlimited.</summary>
    public int SpeedLimitKBps { get => _speedLimit; set => _speedLimit = Math.Max(0, value); }

    /// <summary>Set the saved file's modified time to the server's Last-Modified. Off by default.</summary>
    public bool UseServerFileTime { get; set; }

    /// <summary>Keep Windows from sleeping while a download is running. On by default.</summary>
    public bool KeepAwake { get; set; } = true;

    // The three tool paths default to EDM's own copies, which the background updater downloads when missing
    // (see ToolAutoUpdate); until then a missing file falls back to the copy on PATH (see Tools.Find). Empty = the copy on PATH.

    /// <summary>Path to ffmpeg.exe, used to merge separate audio and video.</summary>
    public string FfmpegPath { get; set; } = ToolInstaller.FfmpegExe;

    /// <summary>Path to yt-dlp.exe, used to extract videos from pages (YouTube, Facebook, X ...).</summary>
    public string YtDlpPath { get; set; } = ToolInstaller.YtDlpExe;

    /// <summary>Path to deno.exe, the JavaScript runtime yt-dlp uses to solve YouTube's player challenge.</summary>
    public string DenoPath { get; set; } = ToolInstaller.DenoExe;

    /// <summary>Optional Netscape cookies.txt passed to yt-dlp for pages that need a login.</summary>
    public string CookiesFile { get; set; } = "";

    /// <summary>A <see cref="VideoCodec"/> value: AV1, then VP9, then H.264, with Opus audio (the smallest files).</summary>
    public const string CodecSmall = "small";
    /// <summary>A <see cref="VideoCodec"/> value: H.264 with m4a audio (plays everywhere).</summary>
    public const string CodecCompat = "compat";

    public static bool IsVideoCodec(string? v) => v is CodecSmall or CodecCompat;

    string _videoCodec = CodecSmall;
    /// <summary>Which codec a video page's download prefers among formats of the same quality, wherever the page comes from. An unknown value becomes <see cref="CodecSmall"/>.</summary>
    public string VideoCodec { get => _videoCodec; set => _videoCodec = IsVideoCodec(value) ? value : CodecSmall; }

    /// <summary>The choices of <see cref="VideoQuality"/>: the picture's short side, 0 for the best.</summary>
    public static readonly IReadOnlyList<int> VideoQualities = new[] { 0, 2160, 1440, 1080, 720, 480, 360 };

    int _videoQuality;
    /// <summary>
    /// The most quality (the picture's short side, 720 for 720p; 0 for the best) of a video page or stream added without a quality or a row of its
    /// quality menu. A value not in <see cref="VideoQualities"/> becomes 0.
    /// </summary>
    public int VideoQuality { get => _videoQuality; set => _videoQuality = VideoQualities.Contains(value) ? value : 0; }

    public int ConnectionsFor(string host) =>
        Clamp(HostConnections.TryGetValue(host, out var n) ? n : Connections);

    public static int Clamp(int n) => Math.Clamp(n, 1, MaxConnectionsLimit);

    /// <summary>
    /// Applies a settings change (the "setConfig" wire shape; absent keys stay as they are). The one place that maps
    /// setting keys to fields, used by the engine for IPC and by the CLI for offline edits.
    /// </summary>
    public void Apply(System.Text.Json.Nodes.JsonObject change)
    {
        // validate everything first so a bad value leaves the config untouched
        var dir = (string?)change["downloadDir"] is { Length: > 0 } d ? Path.GetFullPath(d) : null;
        var ffmpeg = ExistingFileOrEmpty((string?)change["ffmpegPath"], "ffmpeg", ToolInstaller.FfmpegExe);
        var ytdlp = ExistingFileOrEmpty((string?)change["ytdlpPath"], "yt-dlp", ToolInstaller.YtDlpExe);
        var deno = ExistingFileOrEmpty((string?)change["denoPath"], "deno", ToolInstaller.DenoExe);
        var cookies = ExistingFileOrEmpty((string?)change["cookiesFile"], "cookies file");
        int? connections = (int?)change["connections"], speedLimit = (int?)change["speedLimitKBps"], maxJobs = (int?)change["maxConcurrentJobs"], quality = (int?)change["videoQuality"];
        var codec = (string?)change["videoCodec"];
        if (codec != null && !IsVideoCodec(codec)) throw new ArgumentException($"video codec must be {CodecSmall} or {CodecCompat}, got \"{codec}\"");
        if (quality is { } vq && !VideoQualities.Contains(vq)) throw new ArgumentException($"video quality must be one of {string.Join(", ", VideoQualities)}, got {vq}");
        bool? keepAwake = (bool?)change["keepAwake"], serverFileTime = (bool?)change["useServerFileTime"];
        var hosts = change["hostConnections"] is System.Text.Json.Nodes.JsonObject hc
            ? WithHosts(_hostConnections, hc.Select(p => KeyValuePair.Create(p.Key, (int?)p.Value ?? 0)).ToList())
            : null;

        if (connections != null) Connections = connections.Value;
        if (dir != null) DownloadDir = dir;
        if (speedLimit != null) SpeedLimitKBps = speedLimit.Value;
        if (maxJobs != null) MaxConcurrentJobs = maxJobs.Value;
        if (keepAwake != null) KeepAwake = keepAwake.Value;
        if (serverFileTime != null) UseServerFileTime = serverFileTime.Value;
        if (ffmpeg != null) FfmpegPath = ffmpeg;
        if (ytdlp != null) YtDlpPath = ytdlp;
        if (deno != null) DenoPath = deno;
        if (cookies != null) CookiesFile = cookies;
        if (codec != null) VideoCodec = codec;
        if (quality != null) VideoQuality = quality.Value;
        if (hosts != null) _hostConnections = hosts;
    }

    /// <summary>
    /// A setting that names a file: null = not given, "" = cleared (a tool's copy on PATH, or no cookies file), else the full path of a file that must
    /// exist. <paramref name="own"/>, EDM's own copy of a tool, may be missing: it is about to be downloaded.
    /// </summary>
    static string? ExistingFileOrEmpty(string? path, string what, string? own = null)
    {
        if (path == null || path.Length == 0) return path;
        var full = Path.GetFullPath(path);
        return File.Exists(full) || string.Equals(full, own, StringComparison.OrdinalIgnoreCase) ? full : throw new ArgumentException($"{what} not found: {path}");
    }

    // ---- persistence ----
    /// <summary>
    /// %LOCALAPPDATA%\EDM: settings.json, the download list, the log and the tools. Everything lives here, not in Roaming:
    /// it is machine-specific and the tools are large.
    /// </summary>
    public static string Dir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EDM" + Instance.Suffix);

    /// <summary>The "engine" section of <see cref="SettingsFile"/> in <paramref name="dir"/> (null = <see cref="Dir"/>).</summary>
    public static AppConfig Load(string? dir = null) => SettingsFile.Read<AppConfig>("engine", dir);

    /// <summary>Writes the "engine" section of settings.json in <paramref name="dir"/> (null = <see cref="Dir"/>). Throws when it cannot.</summary>
    public void Save(string? dir = null) => SettingsFile.Write("engine", this, dir);
}
