using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EDM.Extraction;

/// <summary>The page needs a signed-in session. The browser extension reacts by sending its cookies and asking again.</summary>
public sealed class LoginRequiredException : InvalidOperationException
{
    public LoginRequiredException(string message) : base(message) { }
}

/// <summary>A video page and how to read it. <see cref="Cookies"/>: the browser's login session (Netscape cookies.txt text), if any. <see cref="Codec"/>: an <see cref="AppConfig.VideoCodec"/> value.</summary>
public sealed record PageQuery(string Url, string? Cookies, string Codec, string? AudioTags = null);

/// <summary>
/// Turns a web page URL (YouTube, Facebook, X, Instagram, ...) into what can be downloaded from it, by asking yt-dlp (<see cref="IYtDlp"/>).
/// The one entry for every caller (<see cref="Intake"/>, the <c>formats</c> and <c>streams</c> requests of <see cref="IpcServer"/>, the CLI through Intake).
/// Owns which cookies are sent and in what order, the time allowed for each yt-dlp run, the friendly errors (<see cref="ExtractorErrors"/>),
/// the cache of answers, and extract.log. <see cref="FormatChooser"/> decides what to download from the answer.
/// </summary>
public sealed class PageInfo
{
    /// <summary>Hosts where "extract the video from the page" is almost always what the user wants. The extension's VIDEO_PAGE list (extension/sites.js) names the same sites; tests/video-sites.json keeps the two in step.</summary>
    public static readonly IReadOnlyList<string> VideoHosts =
        new[] { "youtube.com", "youtu.be", "facebook.com", "fb.watch", "x.com", "twitter.com", "instagram.com", "tiktok.com", "vimeo.com", "reddit.com", "dailymotion.com", "twitch.tv" };

    public static bool LooksLikeVideoPage(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var h = u.Host.ToLowerInvariant();
        return VideoHosts.Any(x => h == x || h.EndsWith("." + x));
    }

    public const string TimeoutMessage = "Timed out extracting the video from the page.";

    // The extraction takes seconds, so the quality menu asks for it ahead of time and the click that follows reuses it.
    // Stream URLs stay valid for hours; ten minutes is plenty.
    static readonly TimeSpan Ttl = TimeSpan.FromMinutes(10);
    static readonly TimeSpan VersionTimeout = TimeSpan.FromSeconds(10);
    static readonly object LogGate = new();

    readonly AppConfig _cfg;
    readonly IYtDlp _ytDlp;
    readonly string _logFile;
    readonly object _gate = new();
    readonly Dictionary<string, Entry> _cache = new();

    /// <param name="attemptTimeout">Time allowed for each yt-dlp run (a page can take two: with and without cookies); default 60 s,
    /// <see cref="Timeout.InfiniteTimeSpan"/> for none. Running out fails with <see cref="TimeoutException"/> and no further attempt.</param>
    /// <param name="logFile">Where every run is logged; default extract.log beside settings.json.</param>
    public PageInfo(AppConfig cfg, IYtDlp? ytDlp = null, TimeSpan? attemptTimeout = null, string? logFile = null)
    {
        _cfg = cfg; _ytDlp = ytDlp ?? new YtDlpProcess(cfg);
        AttemptTimeout = attemptTimeout ?? TimeSpan.FromSeconds(60);
        _logFile = logFile ?? Path.Combine(AppConfig.Dir, "extract.log");
    }

    public TimeSpan AttemptTimeout { get; }

    /// <summary>The quality menu: the page title and one row per choice, with sizes checked against the server where yt-dlp only estimates them.</summary>
    public async Task<(string Title, List<FormatChooser.Choice> Items)> ChoicesAsync(PageQuery q, CancellationToken ct)
    {
        var d = await GetAsync(q.Url, q.Cookies, ct).ConfigureAwait(false);
        await ResolveSizesAsync(d, ct).ConfigureAwait(false);
        var list = FormatChooser.ListChoices(d, q.Codec, q.AudioTags);
        Log.Write("page", $"{Log.Url(q.Url)}: quality menu has {list.Items.Count} row(s): {string.Join(" | ", list.Items.Select(i => i.Id + " " + i.Label))} (codec {q.Codec}, audio track {(string.IsNullOrEmpty(q.AudioTags) ? "original" : q.AudioTags)})");
        return list;
    }

    /// <summary>The quality menu of a stream (<see cref="StreamChoicesAsync"/>). <see cref="ByYtDlp"/>: yt-dlp listed it, so a row's id is a yt-dlp format
    /// id of the stream's address (downloaded like a row of <see cref="ChoicesAsync"/>); otherwise it is a quality for <see cref="DownloadRequest.Quality"/>.</summary>
    public sealed record StreamMenu(bool ByYtDlp, List<FormatChooser.Choice> Items);

    /// <summary>Time allowed for each of the two ways <see cref="StreamChoicesAsync"/> reads a stream.</summary>
    static readonly TimeSpan StreamStepTimeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The quality menu for a stream address (an HLS playlist the browser sniffed on a page no extractor knows). yt-dlp's list when it has an
    /// extractor of its own for that address (Wistia, for one: exact sizes, the uploader's original file); else one row per quality (the picture's short side) of the
    /// master playlist, read by EDM with the request's referrer, user agent and cookie. The generic extractor's list is never used, because yt-dlp
    /// would fetch the playlist without them. Null when there is nothing to choose (a media playlist, or no sizes); a playlist that cannot be read
    /// throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public async Task<StreamMenu?> StreamChoicesAsync(DownloadRequest rq, string? cookies, string codec, CancellationToken ct)
    {
        using (var step = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            step.CancelAfter(StreamStepTimeout);
            try
            {
                var d = await GetAsync(rq.Url, cookies, step.Token).ConfigureAwait(false);
                if ((string?)d["extractor_key"] is not (null or "Generic"))
                {
                    await ResolveSizesAsync(d, step.Token).ConfigureAwait(false);
                    var (_, items) = FormatChooser.ListChoices(d, codec, null);
                    if (items.Count > 0) return new StreamMenu(true, items);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is InvalidOperationException or TimeoutException or OperationCanceledException or FileNotFoundException) { } // yt-dlp has nothing, or is not installed: the playlist itself is read below
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(StreamStepTimeout);
        try
        {
            var rows = await Transfers.Hls.QualitiesAsync(rq, limit.Token).ConfigureAwait(false);
            return rows == null ? null : new StreamMenu(false, rows.Select(r => new FormatChooser.Choice(r.Id, r.Label, false)).ToList());
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or OperationCanceledException or UriFormatException)
        {
            throw new InvalidOperationException("Could not read the stream's playlist.");
        }
    }

    /// <summary>The download for a menu row (<paramref name="formatId"/>), or, when it is null, for the best quality, at most <paramref name="maxQuality"/>p when that is above 0.</summary>
    public async Task<FormatChooser.Result> ChooseAsync(PageQuery q, string? formatId, int connections, CancellationToken ct, int maxQuality = 0)
    {
        var d = await GetAsync(q.Url, q.Cookies, ct).ConfigureAwait(false);
        var r = FormatChooser.Choose(d, q.Url, connections, q.Codec, formatId, q.AudioTags, maxQuality);
        Log.Write("page", $"{Log.Url(q.Url)}: chose {(formatId != null ? "row " + formatId : maxQuality > 0 ? $"the best quality up to {maxQuality}p" : "the best quality")} -> {r.Description}; video {Log.Url(r.Request.Url)}{(r.Request.AudioUrl != null ? "; audio " + Log.Url(r.Request.AudioUrl) : "")}; {r.Request.Headers.Count} header(s) from yt-dlp{(r.Warning != null ? "; warning: " + r.Warning : "")}");
        return r;
    }

    // ---- cache: one extraction per page, whatever login it ran with; callers that ask while it runs wait for it

    sealed class Entry
    {
        public required string Key;
        public required DateTime At;
        public readonly CancellationTokenSource Cts = new();
        public Task<JsonObject> Task = null!;
        public int Waiters;
    }

    /// <summary>yt-dlp's description of the page (the "info dict"). The caller gets its own copy and may change it.</summary>
    internal async Task<JsonObject> GetAsync(string pageUrl, string? browserCookies, CancellationToken ct)
    {
        var login = LoginFor(browserCookies);
        var key = pageUrl;
        Entry e;
        lock (_gate)
        {
            var now = DateTime.UtcNow;
            foreach (var old in _cache.Values.Where(x => now - x.At > Ttl && x.Waiters == 0).ToList()) _cache.Remove(old.Key);
            if (!_cache.TryGetValue(key, out e!))
            {
                e = new Entry { Key = key, At = now };
                _cache[key] = e;
                Log.Write("page", $"no saved reading of {Log.Url(pageUrl)}, asking yt-dlp (login: {(login.Text != null ? "browser cookies" : login.File != null ? "cookies.txt" : "none")})");
                e.Task = FetchOnceAsync(e, pageUrl, login);
            }
            else Log.Write("page", $"{Log.Url(pageUrl)}: {(e.Task.IsCompleted ? $"reusing the reading made {(now - e.At).TotalSeconds:0} s ago" : "joining the reading in progress")}");
            e.Waiters++;
        }
        try
        {
            var d = await e.Task.WaitAsync(ct).ConfigureAwait(false);
            return d.DeepClone().AsObject(); // the cached answer is never handed out: callers change their copy (sizes)
        }
        finally
        {
            lock (_gate)
            {
                // the last caller gave up: stop yt-dlp, and the next caller starts afresh
                if (--e.Waiters == 0 && !e.Task.IsCompleted) { Log.Write("page", $"{Log.Url(pageUrl)}: every caller gave up, stopping yt-dlp"); e.Cts.Cancel(); Forget(e); }
            }
        }
    }

    async Task<JsonObject> FetchOnceAsync(Entry e, string pageUrl, Login login)
    {
        await Task.Yield(); // leave the cache lock before yt-dlp starts
        try { return await FetchAsync(pageUrl, login, e.Cts.Token).ConfigureAwait(false); }
        catch { lock (_gate) Forget(e); throw; } // a failure is never cached: the next caller tries again
    }

    void Forget(Entry e)
    {
        if (_cache.TryGetValue(e.Key, out var cur) && cur == e) _cache.Remove(e.Key);
    }

    // ---- which cookies, and in what order

    /// <summary>The login sent with a cookie attempt: the browser's cookies win over a cookies.txt from the config.</summary>
    readonly record struct Login(string? Text, string? File)
    {
        public bool Any => Text != null || File != null;
    }

    Login LoginFor(string? browserCookies)
    {
        if (!string.IsNullOrWhiteSpace(browserCookies))
            return new Login(browserCookies, null);
        var f = _cfg.CookiesFile;
        if (!string.IsNullOrWhiteSpace(f) && File.Exists(f)) return new Login(null, f);
        return new Login(null, null);
    }

    async Task<JsonObject> FetchAsync(string pageUrl, Login login, CancellationToken ct)
    {
        // Anonymous first, on every site: most videos need no login, and the login stays out of the run unless the page asks for it.
        try { return await AttemptAsync(pageUrl, login, true, ct).ConfigureAwait(false); }
        catch (InvalidOperationException) when (login.Any)
        {
            return await AttemptAsync(pageUrl, login, false, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One yt-dlp run within <see cref="AttemptTimeout"/>. A failure becomes a friendly <see cref="InvalidOperationException"/> (or <see cref="LoginRequiredException"/>).</summary>
    async Task<JsonObject> AttemptAsync(string pageUrl, Login login, bool anonymous, CancellationToken ct)
    {
        var kind = anonymous ? "anonymous" : login.Text != null ? "browser cookies" : "cookies.txt";
        // yt-dlp writes its cookie jar back into the file it is given, so it always gets a copy of its own: the configured cookies.txt
        // is never changed, and two runs at once never write the same file.
        string? tmpCookies = null;
        if (!anonymous && login.Any)
        {
            tmpCookies = Path.Combine(Path.GetTempPath(), "edm-" + Guid.NewGuid().ToString("N") + ".txt");
            if (login.Text != null) File.WriteAllText(tmpCookies, login.Text);
            else
                try { File.Copy(login.File!, tmpCookies); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    try { File.Delete(tmpCookies); } catch { }
                    throw new InvalidOperationException($"Could not read the cookies file {login.File}: {e.Message}");
                }
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (AttemptTimeout != Timeout.InfiniteTimeSpan) limit.CancelAfter(AttemptTimeout);
        var clock = Stopwatch.StartNew();
        YtDlpRun run;
        try { run = await _ytDlp.RunAsync(pageUrl, tmpCookies, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            LogRun(kind, pageUrl, "timed out", clock.Elapsed, null);
            throw new TimeoutException(TimeoutMessage);
        }
        finally { if (tmpCookies != null) try { File.Delete(tmpCookies); } catch { } }

        JsonObject? d = null;
        if (run.ExitCode == 0 && !string.IsNullOrWhiteSpace(run.Output))
            try { d = JsonNode.Parse(run.Output) as JsonObject; } catch (JsonException) { }
        if (d != null)
        {
            LogRun(kind, pageUrl, "ok", clock.Elapsed, null);
            var fm = d["formats"]?.AsArray() ?? new JsonArray();
            var clients = string.Join(",", fm.Select(f => System.Web.HttpUtility.ParseQueryString(Uri.TryCreate((string?)f?["url"], UriKind.Absolute, out var fu) ? fu.Query : "")["c"]).Where(c => c != null).Distinct());
            Log.Write("page", $"{Log.Url(pageUrl)}: yt-dlp read it ({kind}, {clock.Elapsed.TotalSeconds:0.0} s): extractor {(string?)d["extractor_key"]}, {fm.Count} format(s), player client(s) [{clients}], title \"{FormatChooser.CleanTitle((string?)d["title"] ?? "")}\"");
            return d;
        }

        var raw = run.Error.Length > 0 ? run.Error : $"exit code {run.ExitCode}, {(string.IsNullOrWhiteSpace(run.Output) ? "no output" : "output is not a JSON object")}";
        LogRun(kind, pageUrl, "failed", clock.Elapsed, raw);
        var line = raw.Split('\n').LastOrDefault(l => l.Contains("ERROR")) ?? raw;
        var noJsRuntime = !run.JsRuntimeGiven && run.Error.Contains("JavaScript runtime", StringComparison.OrdinalIgnoreCase);
        // An anonymous failure with a login at hand only leads to the retry with it, so its message (and the version check for the note) is never shown.
        var retried = anonymous && login.Any;
        var friendly = await ExtractorErrors.DescribeAsync(line, () => retried ? Task.FromResult("") : OutdatedNoteAsync(ct), anonymous, noJsRuntime).ConfigureAwait(false);
        if (friendly.NeedsLogin) throw new LoginRequiredException(friendly.Message);
        throw new InvalidOperationException(friendly.Message);
    }

    /// <summary>Sites change often and old yt-dlp builds stop working: say so when the one in use is months old.</summary>
    async Task<string> OutdatedNoteAsync(CancellationToken ct)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(VersionTimeout);
            var v = await _ytDlp.VersionAsync(limit.Token).ConfigureAwait(false);
            var parts = (v ?? "").Split('.');
            if (parts.Length >= 3 && DateTime.TryParse($"{parts[0]}-{parts[1]}-{parts[2]}", out var built) && DateTime.UtcNow - built > TimeSpan.FromDays(120))
                return $" Your yt-dlp ({v}) is out of date, which may be the cause: update it in Settings.";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch { }
        return "";
    }

    /// <summary>Every yt-dlp run goes to extract.log: a line with the time, attempt, URL, outcome and duration, and for a failure the raw error below it (the user only sees a friendly message). At 200 KB the file becomes extract.log.old (replacing the previous one), so the last 200-400 KB of history always survives.</summary>
    void LogRun(string attempt, string pageUrl, string outcome, TimeSpan took, string? rawError)
    {
        try
        {
            lock (LogGate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logFile)!);
                if (File.Exists(_logFile) && new FileInfo(_logFile).Length > 200_000) File.Move(_logFile, _logFile + ".old", true);
                var head = $"{DateTime.Now:s}  {attempt}  {pageUrl}  {outcome}  {took.TotalSeconds:0.0}s\n";
                File.AppendAllText(_logFile, rawError == null ? head : head + rawError + "\n\n");
                if (outcome != "ok") Log.Write("page", $"{Log.Url(pageUrl)}: yt-dlp {outcome} ({attempt}, {took.TotalSeconds:0.0} s) {(rawError ?? "").Split('\n').LastOrDefault(l => l.Contains("ERROR")) ?? ""}");
            }
        }
        catch { }
    }

    /// <summary>
    /// yt-dlp's filesize_approx for plain HTTP formats can be several times the real size (X lists the nominal bitrate:
    /// 36 MB for a 6.7 MB file). Replaces it with the Content-Length of a HEAD request; on any failure the estimate stays.
    /// </summary>
    static async Task ResolveSizesAsync(JsonObject d, CancellationToken ct)
    {
        var topHeaders = FormatChooser.ReadHeaders(d["http_headers"]);
        var work = new List<Task<(JsonObject F, long Length)>>();
        foreach (var n in d["formats"]?.AsArray() ?? new JsonArray())
        {
            if (n is not JsonObject f || f["filesize"] != null || f["filesize_approx"] == null) continue;
            var url = (string?)f["url"];
            if (string.IsNullOrEmpty(url) || ((string?)f["protocol"] ?? "https") is not ("https" or "http")) continue;
            var headers = FormatChooser.ReadHeaders(f["http_headers"], topHeaders);
            work.Add(Task.Run(async () =>
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Head, url);
                    foreach (var h in headers) req.Headers.TryAddWithoutValidation(h.Key, h.Value);
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(TimeSpan.FromSeconds(4));
                    using var resp = await Http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode && resp.Content.Headers.ContentLength is > 0 and var len) return (f, len);
                }
                catch { }
                return (f, 0L);
            }, ct));
        }
        // JsonNode is not thread-safe: the sizes are written here, on one thread, after every request is done
        foreach (var (f, len) in await Task.WhenAll(work).ConfigureAwait(false)) if (len > 0) f["filesize"] = len;
    }
}
