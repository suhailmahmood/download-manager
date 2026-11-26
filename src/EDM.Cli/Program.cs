using System.Text.Json.Nodes;

namespace EDM.Cli;

public static class Program
{
    const string Usage = """
        Easy Download Manager (EDM)

        edm get <url> [-n N] [-a audioUrl] [-o dir] [-f name] [-r referrer] [-H "Key: value"]...
                                            download in this process (no daemon needed), live progress
        edm page <url> [-o dir] [-f name] [--codec small|compat]
                                            extract the video from a web page (YouTube, Facebook, X ...) with yt-dlp, then download it
                                            at the configured quality; --codec overrides the configured codec
        edm add <url> [options of get]      hand the download to the background engine
        edm list                            downloads known to the engine
        edm pause|resume <id>
        edm remove <id> [--delete]          --delete also removes partial/finished files
        edm config                          show settings
        edm config connections <1-64>       parallel connections per download (default 16)
        edm config dir <path>               default download folder
        edm config limit <KB/s>             global speed limit, 0 = unlimited
        edm config jobs <1-32>              downloads running at once
        edm config codec <small|compat>     video codec of video pages: small = newer (AV1/VP9), smaller files;
                                            compat = compatible (H.264), larger files
        edm config quality <N|0>            default video quality of video pages and streams: 2160, 1440, 1080, 720, 480 or 360,
                                            0 = highest
        edm config ffmpeg <file|path|own>   ffmpeg.exe used to merge separate audio and video
        edm config ytdlp <file|path|own>    yt-dlp.exe used by "page"
        edm config deno <file|path|own>     deno.exe, the JavaScript runtime yt-dlp uses for YouTube
                                            (path = the copy on PATH, own = EDM's own copy, downloaded by the app)
        edm config cookies <file|none>      cookies.txt for pages that need a login
        edm config host <host> <N|0>        per-host connection override (0 = remove)
        edm serve                           run the background engine
        edm install                         register the native messaging host for the EDM extension in Chrome, Edge and Firefox
        edm install --extension-id <id>     register for Chrome and Edge only, allowing the extension with that id
        edm install --firefox-id <id>       register for Firefox only, allowing the add-on with that id
        edm uninstall                       remove all registrations

        Exit codes: 0 done, 1 usage shown, 2 error, 3 the download of "get" or "page" failed or was paused.
        """;

    public static async Task<int> Main(string[] args)
    {
        // invariant globalization is on for this exe: the invariant culture formats like en-US (no named cultures exist)
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
        // Chrome/Edge start native hosts with the extension origin as first argument.
        // Firefox starts them with the host manifest path, then the add-on id.
        if (args.Any(a => a.StartsWith("chrome-extension://") || a.StartsWith("--parent-window")) || IsFirefoxLaunch(args))
            return await NativeHost.RunAsync();
        if (args.Length == 0) { Console.WriteLine(Usage); return 1; }
        try
        {
            switch (args[0])
            {
                case "help" or "-h" or "--help" or "/?": Console.WriteLine(Usage); return 0;
                case "get": return await GetAsync(args[1..]);
                case "page": return await GetAsync(args[1..], page: true);
                case "add": return await AddAsync(args[1..]);
                case "list": return await ListAsync();
                case "pause": return await SimpleAsync("pause", args[1..]);
                case "resume": return await SimpleAsync("resume", args[1..]);
                case "remove": return await RemoveAsync(args[1..]);
                case "serve": return await ServeAsync();
                case "config": return await ConfigAsync(args[1..]);
                case "install": return Install(args[1..]);
                case "uninstall": return Uninstall();
                default: Console.Error.WriteLine("unknown command " + args[0]); Console.Error.WriteLine(Usage); return 1;
            }
        }
        catch (Exception e) { Console.Error.WriteLine("error: " + e.Message); return 2; }
    }

    /// <summary>The saved engine settings; a settings file that could not be read is reported on stderr (defaults are used).</summary>
    static AppConfig LoadConfig()
    {
        var cfg = AppConfig.Load();
        if (SettingsFile.Problem is { } problem) Console.Error.WriteLine("warning: " + problem.Replace('\n', ' '));
        return cfg;
    }

    // ------------------------------------------------------------------ engine
    static async Task<int> ServeAsync()
    {
        using var session = EngineSession.TryOpen(EngineHost.Current, LoadConfig());
        if (session == null) return 0; // already running
        foreach (var p in session.Problems) Console.Error.WriteLine("warning: " + p.Message.Replace('\n', ' '));
        using var cts = new CancellationTokenSource();
        await session.Start(new IpcServer(session.Manager) { OnShutdown = () => cts.CancelAfter(300) }, cts.Token);
        return 0;
    }

    /// <summary>The URL (the one argument that is not an option) and the options of get, page and add, in any order.</summary>
    static DownloadRequest ParseRequest(string[] a)
    {
        string? url = null;
        var rq = new DownloadRequest { Url = "" };
        for (int i = 0; i < a.Length; i++)
        {
            switch (a[i])
            {
                case "-n": rq.Connections = Number(a, ref i); break;
                case "-o": rq.OutputDir = Path.GetFullPath(Value(a, ref i)); break;
                case "-f": rq.FileName = Value(a, ref i); break;
                case "-a": rq.AudioUrl = Value(a, ref i); break;
                case "-r": rq.Referrer = Value(a, ref i); break;
                case "-H":
                    var kv = Value(a, ref i); int c = kv.IndexOf(':');
                    if (c <= 0) throw new ArgumentException($"-H needs \"Key: value\", got \"{kv}\"");
                    rq.Headers[kv[..c].Trim()] = kv[(c + 1)..].Trim();
                    break;
                default:
                    if (a[i].StartsWith('-')) throw new ArgumentException("unknown option " + a[i]);
                    if (url != null) throw new ArgumentException("more than one URL: " + a[i]);
                    url = a[i];
                    break;
            }
        }
        rq.Url = url ?? throw new ArgumentException("url missing");
        return rq;
    }

    /// <summary>The value after the option at <paramref name="i"/>, which moves onto it.</summary>
    static string Value(string[] a, ref int i) =>
        ++i < a.Length ? a[i] : throw new ArgumentException($"{a[i - 1]} needs a value");

    static int Number(string[] a, ref int i)
    {
        var v = Value(a, ref i);
        return int.TryParse(v, out var n) ? n : throw new ArgumentException($"{a[i - 1]} needs a number, got \"{v}\"");
    }

    /// <summary>The value of option <paramref name="name"/>, taken out of <paramref name="a"/>; null when it is not there.</summary>
    static string? TakeOption(ref string[] a, string name)
    {
        int i = Array.IndexOf(a, name);
        if (i < 0) return null;
        var v = Value(a, ref i);
        a = a.Take(i - 1).Concat(a.Skip(i + 1)).ToArray();
        return v;
    }

    static string CodecValue(string v) =>
        AppConfig.IsVideoCodec(v) ? v : throw new ArgumentException($"--codec must be {AppConfig.CodecSmall} or {AppConfig.CodecCompat}, got \"{v}\"");

    static async Task<int> GetAsync(string[] a, bool page = false)
    {
        var codec = page && TakeOption(ref a, "--codec") is { } c ? CodecValue(c) : null;
        var rq = ParseRequest(a);
        var cfg = LoadConfig();
        if (page)
        {
            Console.WriteLine("extracting with yt-dlp ...");
            var (prepared, extracted) = await Intake.PrepareAsync(rq.Url, new IntakeOptions
            {
                AsPage = true, Connections = rq.Connections, OutputDir = rq.OutputDir, FileName = rq.FileName, Codec = codec,
            }, cfg, new PageInfo(cfg, attemptTimeout: Timeout.InfiniteTimeSpan));
            Console.WriteLine($"{extracted!.Title}  [{extracted.Description}]");
            rq = prepared;
        }
        var limiter = new SpeedLimiter { BytesPerSecond = (long)cfg.SpeedLimitKBps * 1024 };
        var job = new DownloadJob(rq, cfg, limiter);
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        var run = job.RunAsync(stop.Token);
        var start = DateTime.UtcNow;
        while (!run.IsCompleted)
        {
            await Task.WhenAny(run, Task.Delay(500));
            Console.Write($"\r{job.State,-11} {JobText.Progress(job.Downloaded, job.Total)}  " +
                $"{JobText.Percent(job.Fraction),4}  {JobText.Speed(job.Speed)}  conns {job.ActiveConnections}   ");
        }
        Console.WriteLine();
        if (job.State == JobState.Completed)
        {
            var secs = (DateTime.UtcNow - start).TotalSeconds;
            Console.WriteLine($"saved {job.FilePath}  ({JobText.Size(job.Downloaded)} in {secs:F1}s, avg {JobText.Speed(job.Downloaded / Math.Max(0.001, secs))})");
            return 0;
        }
        Console.Error.WriteLine(job.State == JobState.Paused ? "paused (run the same command again to resume)" : "failed: " + job.Error);
        return 3;
    }

    // --------------------------------------------------------- talk to engine
    static Task<JsonObject> CallAsync(JsonObject req) => IpcClient.CallAsync(req);

    static async Task<int> AddAsync(string[] a)
    {
        var rq = ParseRequest(a);
        var o = Protocol.AddRequest(rq);
        var r = await CallAsync(o);
        Console.WriteLine("queued " + (string?)r["id"]);
        return 0;
    }

    static async Task<int> ListAsync()
    {
        var r = await CallAsync(Protocol.Request("list"));
        foreach (var j in r["jobs"]!.AsArray())
        {
            double fr = (double)j!["fraction"]!;
            Console.WriteLine($"{(string?)j["id"],-8} {(string?)j["state"],-11} {JobText.Percent(fr),4} " +
                $"{JobText.Speed((double)j["speed"]!)}  {Path.GetFileName((string?)j["file"]) ?? (string?)j["url"]}{(j["error"] != null ? "  ! " + (string?)j["error"] : "")}");
        }
        return 0;
    }

    static async Task<int> SimpleAsync(string cmd, string[] a)
    {
        if (a.Length == 0) throw new ArgumentException("id missing");
        await CallAsync(Protocol.Request(cmd, a[0]));
        return 0;
    }

    static async Task<int> RemoveAsync(string[] a)
    {
        var id = a.FirstOrDefault(x => x != "--delete") ?? throw new ArgumentException("id missing");
        await CallAsync(Protocol.RemoveRequest(id, a.Contains("--delete")));
        return 0;
    }

    // ------------------------------------------------------------------ config
    static async Task<int> ConfigAsync(string[] a)
    {
        var cfg = LoadConfig();
        var change = Protocol.Request("setConfig"); // applied by the running engine (it owns the config while it runs) or, offline, by AppConfig.Apply
        if (a.Length == 1) throw new ArgumentException($"config {a[0]} needs a value");
        if (a.Length >= 2)
        {
            int Int(string v) => int.TryParse(v, out var n) ? n : throw new ArgumentException($"config {a[0]} needs a number, got \"{v}\"");
            switch (a[0])
            {
                // values are checked or clamped by AppConfig.Apply
                case "connections": change["connections"] = Int(a[1]); break;
                case "dir": change["downloadDir"] = Path.GetFullPath(a[1]); break; // relative to this shell, not to the engine's folder
                case "limit": change["speedLimitKBps"] = Int(a[1]); break;
                case "jobs": change["maxConcurrentJobs"] = Int(a[1]); break;
                case "codec": change["videoCodec"] = a[1]; break;
                case "quality": change["videoQuality"] = Int(a[1]); break;
                // existence is checked by AppConfig.Apply (in the engine or here); paths are made absolute here because they are relative to this shell
                case "ffmpeg": change["ffmpegPath"] = ToolSetting(a[1], ToolInstaller.FfmpegExe); break;
                case "ytdlp": change["ytdlpPath"] = ToolSetting(a[1], ToolInstaller.YtDlpExe); break;
                case "deno": change["denoPath"] = ToolSetting(a[1], ToolInstaller.DenoExe); break;
                case "cookies": change["cookiesFile"] = a[1] == "none" ? "" : Path.GetFullPath(a[1]); break;
                case "host":
                    if (a.Length < 3) throw new ArgumentException("host <name> <N>");
                    change["hostConnections"] = new JsonObject { [a[1]] = Int(a[2]) };
                    break;
                default: throw new ArgumentException("unknown setting " + a[0]);
            }
            if (IpcClient.IsListening())
            {
                await CallAsync(change); // the engine applies and saves it, so its in-memory copy cannot overwrite it later
                cfg = LoadConfig();
                Console.WriteLine("applied to the running engine");
            }
            else { cfg.Apply(change); cfg.Save(); Console.WriteLine("saved"); }
        }
        Console.WriteLine($"connections = {cfg.Connections}");
        Console.WriteLine($"dir         = {cfg.DownloadDir}");
        Console.WriteLine($"limit       = {(cfg.SpeedLimitKBps == 0 ? "none" : cfg.SpeedLimitKBps + " KB/s")}");
        Console.WriteLine($"jobs        = {cfg.MaxConcurrentJobs}");
        Console.WriteLine($"codec       = {cfg.VideoCodec}");
        Console.WriteLine($"quality     = {EDM.Presentation.SettingsDraft.QualityLabel(cfg.VideoQuality)}");
        Console.WriteLine($"ytdlp       = {ShowTool(cfg.YtDlpPath, ToolInstaller.YtDlpExe)}");
        Console.WriteLine($"cookies     = {(string.IsNullOrEmpty(cfg.CookiesFile) ? "(none)" : cfg.CookiesFile)}");
        Console.WriteLine($"deno        = {ShowTool(cfg.DenoPath, ToolInstaller.DenoExe)}");
        Console.WriteLine($"ffmpeg      = {ShowTool(cfg.FfmpegPath, ToolInstaller.FfmpegExe)}");
        foreach (var (h, n) in cfg.HostConnections) Console.WriteLine($"host {h} = {n}");
        return 0;
    }

    /// <summary>A tool setting from the command line: "path" is saved as empty (the copy on PATH), "own" as EDM's own copy, anything else as a full file path.</summary>
    static string ToolSetting(string value, string own) =>
        value == "path" ? "" : value == "own" ? own : Path.GetFullPath(value);

    static string ShowTool(string configured, string own) =>
        configured.Length == 0 ? "(the copy on PATH)"
        : string.Equals(configured, own, StringComparison.OrdinalIgnoreCase) ? $"{configured} (EDM's own copy{(File.Exists(own) ? "" : ", not downloaded yet")})"
        : configured;

    // --------------------------------------------------------- native messaging
    /// <summary>Firefox runs the host as: edm.exe &lt;host manifest path&gt; &lt;add-on id&gt;.</summary>
    static bool IsFirefoxLaunch(string[] args) =>
        args.Length == 2
        && args[0].EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        && Path.GetFileName(args[0]).StartsWith("edm_host", StringComparison.OrdinalIgnoreCase)
        && File.Exists(args[0]);

    /// <summary>Registers this edm.exe for both browser families; an id option registers only that family, with that id.</summary>
    static int Install(string[] a)
    {
        var chromeId = TakeOption(ref a, "--extension-id");
        var firefoxId = TakeOption(ref a, "--firefox-id");
        if (chromeId == null && firefoxId == null) (chromeId, firefoxId) = (BrowserHost.ChromeId, BrowserHost.FirefoxId);
        var exe = Environment.ProcessPath!;
        BrowserHost.Register(exe, chromeId, firefoxId);
        if (chromeId != null)
            Console.WriteLine($"registered {BrowserHost.HostName} for Chrome and Edge\n  exe      {exe}\n  manifest {BrowserHost.ChromiumManifestPath}\n  origin   chrome-extension://{chromeId}/");
        if (firefoxId != null)
            Console.WriteLine($"registered {BrowserHost.HostName} for Firefox\n  exe      {exe}\n  manifest {BrowserHost.FirefoxManifestPath}\n  add-on   {firefoxId}");
        return 0;
    }

    static int Uninstall()
    {
        BrowserHost.Unregister();
        Console.WriteLine("unregistered");
        return 0;
    }
}
