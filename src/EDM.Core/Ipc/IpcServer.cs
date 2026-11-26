using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace EDM.Ipc;

/// <summary>
/// Executes the control protocol (<see cref="Protocol"/>) against a <see cref="DownloadManager"/>, served over a named pipe.
/// Requests: ping, add, addPage, formats, streams, addFormat, list, pause, resume, remove, refresh, limit, connections, getConfig, setConfig, show, shutdown.
/// </summary>
public sealed class IpcServer
{
    readonly DownloadManager _mgr;
    readonly string _pipeName;

    /// <summary>Raised when a client sends "shutdown" (a GUI taking over from a headless engine).</summary>
    public Action? OnShutdown { get; set; }
    /// <summary>Raised when a client sends "show" (bring the window to front).</summary>
    public Action? OnShow { get; set; }

    readonly Intake _intake;

    public IpcServer(DownloadManager manager, string? pipeName = null, Intake? intake = null)
    {
        _mgr = manager; _pipeName = pipeName ?? EngineHost.Current.PipeName; _intake = intake ?? new Intake(manager);
    }

    /// <summary>
    /// Serves the pipe until <paramref name="ct"/>, one connection per client, each carrying any number of requests. A pipe instance
    /// that fails before a client is served (a client that connected and left at once) is dropped and the next one is made.
    /// On <paramref name="ct"/> the open connections close too, so a client still holding one (the browser relay) reconnects to
    /// whichever engine runs next instead of handing its next request to this one while it shuts down.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException)
            {
                // no free instance right now: try again shortly rather than stop serving
                try { await Task.Delay(100, ct).ConfigureAwait(false); } catch (OperationCanceledException) { return; }
                continue;
            }
            try { await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { await pipe.DisposeAsync().ConfigureAwait(false); return; }
            catch (IOException) { await pipe.DisposeAsync().ConfigureAwait(false); continue; }
            _ = Task.Run(() => HandleAsync(pipe, ct));
        }
    }

    async Task HandleAsync(NamedPipeServerStream pipe, CancellationToken ct)
    {
        await using (pipe)
        {
            try
            {
                using var rd = new StreamReader(pipe, new UTF8Encoding(false));
                await using var wr = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                string? line;
                while ((line = await rd.ReadLineAsync(ct).ConfigureAwait(false)) != null)
                {
                    var reply = await RespondAsync(line).ConfigureAwait(false);
                    await wr.WriteLineAsync(reply.ToJsonString()).ConfigureAwait(false);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
        }
    }

    /// <summary>One request line in, one reply out; any failure becomes {ok:false, error}. This is what the pipe loop calls.</summary>
    public async Task<JsonNode> RespondAsync(string line)
    {
        string what = "?";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        JsonNode reply;
        try
        {
            var m = JsonNode.Parse(line)!.AsObject();
            what = Describe(m);
            reply = await DispatchAsync(m).ConfigureAwait(false);
        }
        catch (Exception e) { reply = Protocol.Fail(e.Message); }
        var ok = reply is JsonObject o && (bool?)o["ok"] == true;
        Log.Write("engine", $"request {what} -> {(ok ? "ok" : "failed: " + (reply as JsonObject)?["error"] + ((bool?)(reply as JsonObject)?["needLogin"] == true ? " (login needed)" : ""))} in {clock.ElapsedMilliseconds} ms");
        return reply;
    }

    /// <summary>A request in one phrase for the log: its command, address and the few fields that steer it. No cookie text or header value.</summary>
    static string Describe(JsonObject m)
    {
        var parts = new List<string> { (string?)m["cmd"] ?? "?" };
        if (m["url"] is JsonValue) parts.Add(Log.Url((string?)m["url"]));
        if (m["audioUrl"] is JsonValue) parts.Add("+audio " + Log.Url((string?)m["audioUrl"]));
        foreach (var k in new[] { "id", "formatId", "audioTags", "quality", "connections", "fileName" }) if (m[k] is JsonValue v) parts.Add($"{k}={v}");
        foreach (var k in new[] { "cookie", "cookies" }) if (m[k] is JsonValue c && !string.IsNullOrEmpty((string?)c)) parts.Add($"{k}=yes");
        if (m["headers"] is JsonObject h) parts.Add($"headers={h.Count}");
        if (m["referrer"] is JsonValue r && !string.IsNullOrEmpty((string?)r)) parts.Add("referrer=" + Log.Url((string?)r));
        return string.Join(" ", parts);
    }

    async Task<JsonNode> DispatchAsync(JsonObject m)
    {
        var cfg = _mgr.Config;
        switch ((string?)m["cmd"])
        {
            case "ping": return Protocol.Ok();
            case "shutdown": OnShutdown?.Invoke(); return Protocol.Ok();
            case "show": OnShow?.Invoke(); return Protocol.Ok();
            case "add":
            {
                var rq = Protocol.ReadAdd(m);
                if (_mgr.CaptureHook is { } hook && hook(rq)) return Protocol.Ok(); // the user is re-triggering a download for a failed job: not a new one
                var job = await _mgr.AddRelinkingAsync(rq, (bool?)m["start"] ?? true).ConfigureAwait(false);
                var r = Protocol.Ok(); r["id"] = job.Id; return r;
            }
            case "addPage":
                return await AddPageAsync(m, formatId: null).ConfigureAwait(false);
            case "formats":
            {
                var q = new PageQuery(Protocol.RequiredUrl(m), (string?)m["cookies"], cfg.VideoCodec, (string?)m["audioTags"]);
                using var deadline = new CancellationTokenSource(PageDeadline);
                try
                {
                    var (title, items) = await _intake.Pages.ChoicesAsync(q, deadline.Token).ConfigureAwait(false);
                    var r = Menu(items); r["title"] = title; return r;
                }
                catch (LoginRequiredException ex) { return LoginRequired(ex); }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return Protocol.Fail(PageInfo.TimeoutMessage); }
            }
            case "streams":
            {
                var menu = await _intake.Pages.StreamChoicesAsync(Protocol.ReadAdd(m), (string?)m["cookies"], cfg.VideoCodec, CancellationToken.None).ConfigureAwait(false);
                if (menu == null) return Protocol.Fail("This stream has no quality choices.");
                var r = Menu(menu.Items);
                if (menu.ByYtDlp) r["engine"] = "ytdlp";
                return r;
            }
            case "addFormat":
                return await AddPageAsync(m, (string?)m["formatId"] ?? throw new ArgumentException("formatId missing")).ConfigureAwait(false);
            case "list":
            {
                var arr = new JsonArray();
                foreach (var j in _mgr.Jobs.TakeLast(100)) arr.Add(Protocol.JobJson(j));
                var r = Protocol.Ok(); r["jobs"] = arr; return r;
            }
            case "pause": _mgr.Pause((string?)m["id"] ?? ""); return Protocol.Ok();
            case "resume":
            {
                // the browser and the CLI cannot ask the user anything: a job with a source problem stays as it is, and the reply says why
                if (_mgr.Find((string?)m["id"] ?? "") is not { } rj || _mgr.ResumeUnattended(rj) || !rj.State.CanResume()) return Protocol.Ok();
                return Protocol.Fail(rj.Problem == SourceProblem.WebPage
                    ? "The saved link now returns a web page. Resume it in Easy Download Manager to give it a fresh link."
                    : "The file on the server has changed. Resume it in Easy Download Manager to decide whether to start over.");
            }
            case "remove":
                await _mgr.RemoveAsync((string?)m["id"] ?? "", (bool?)m["deleteFiles"] ?? false).ConfigureAwait(false);
                return Protocol.Ok();
            case "refresh":
            {
                // a new link for a stopped job that awaits no decision: same fields as "add", headers included
                var link = Protocol.ReadAdd(m);
                if (_mgr.Find((string?)m["id"] ?? "") is not { } fj) return Protocol.Fail("no such download");
                return _mgr.Relink(fj, link, RelinkKind.Refresh) ? Protocol.Ok()
                    : Protocol.Fail("The download is running, finished, or waits for a decision about its source; the link was not changed.");
            }
            case "limit":
                if (_mgr.Find((string?)m["id"] ?? "") is { } lj) lj.SpeedLimitKBps = (int?)m["kbps"] ?? 0;
                return Protocol.Ok();
            case "connections":
                if (_mgr.Find((string?)m["id"] ?? "") is { } cj) _mgr.SetConnections(cj, (int?)m["n"] ?? 0);
                return Protocol.Ok();
            case "getConfig": return Protocol.ConfigReply(cfg);
            case "setConfig":
                _mgr.ChangeConfig(m); // refused for the browser (not a browser command, see Protocol.Sanitize), so only the CLI and GUI can change settings
                return Protocol.ConfigReply(cfg);
            default: throw new ArgumentException("unknown cmd");
        }
    }

    /// <summary>A quality menu reply: one row per choice.</summary>
    static JsonObject Menu(IEnumerable<FormatChooser.Choice> items)
    {
        var arr = new JsonArray();
        foreach (var c in items) arr.Add(new JsonObject { ["id"] = c.Id, ["label"] = c.Label, ["audio"] = c.AudioOnly });
        var r = Protocol.Ok(); r["items"] = arr; return r;
    }

    /// <summary>
    /// Time allowed for a request that reads a page (formats, addPage, addFormat), on top of the page reader's limit per yt-dlp run:
    /// it stays under the extension's 150 s deadline, so the extension gets an answer rather than giving up.
    /// </summary>
    static readonly TimeSpan PageDeadline = TimeSpan.FromSeconds(140);

    /// <summary>
    /// addPage / addFormat: the page in <paramref name="m"/> becomes one download through <see cref="Intake"/>, with the configured codec.
    /// Without a quality, <see cref="AppConfig.VideoQuality"/> is the most quality to download.
    /// </summary>
    async Task<JsonNode> AddPageAsync(JsonObject m, string? formatId)
    {
        using var deadline = new CancellationTokenSource(PageDeadline);
        IntakeResult res;
        try
        {
            res = await _intake.AddAsync(new[] { Protocol.RequiredUrl(m) }, new IntakeOptions
            {
                AsPage = true, Connections = (int?)m["connections"] ?? 0, Cookies = (string?)m["cookies"],
                FormatId = formatId, MaxQuality = (int?)m["quality"] is { } mq ? Math.Max(0, mq) : null, AudioTags = (string?)m["audioTags"], OutputDir = Protocol.OutputDir((string?)m["outputDir"]),
            }, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { return Protocol.Fail(PageInfo.TimeoutMessage); }
        if (res.Failures.Count > 0)
        {
            var f = res.Failures[0];
            if (f.Error is QualityUnknownException) { var q = Protocol.Fail(f.Reason); q["qualityUnknown"] = true; return q; }
            return f.Error is LoginRequiredException ex ? LoginRequired(ex) : Protocol.Fail(f.Reason);
        }
        var (job, page) = (res.Added[0].Job, res.Added[0].Page!);
        var r = Protocol.Ok(); r["id"] = job.Id; r["title"] = page.Title; r["description"] = page.Description;
        if (page.Warning != null) r["warning"] = page.Warning;
        return r;
    }

    static JsonObject LoginRequired(LoginRequiredException ex) => new() { ["ok"] = false, ["needLogin"] = true, ["error"] = ex.Message };
}
