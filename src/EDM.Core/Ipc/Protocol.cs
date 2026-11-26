using System.Text.Json.Nodes;

namespace EDM.Ipc;

/// <summary>
/// The engine control protocol: newline-delimited JSON requests ({cmd, ...}) answered by {ok, ...} or {ok:false, error}.
/// This module owns the wire shapes (replies, request builders for clients), the validation of what a request may carry,
/// and the policy for what the browser may ask for. <see cref="IpcServer"/> executes it; <see cref="IpcClient"/> and
/// <see cref="NativeHost"/> move it over the pipe and stdio.
/// </summary>
public static class Protocol
{
    // ---- replies
    public static JsonObject Ok() => new() { ["ok"] = true };
    public static JsonObject Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    public static JsonObject ConfigReply(AppConfig c) => new()
    {
        ["ok"] = true,
        ["connections"] = c.Connections,
        ["downloadDir"] = c.DownloadDir,
        ["speedLimitKBps"] = c.SpeedLimitKBps,
        ["maxConcurrentJobs"] = c.MaxConcurrentJobs,
        ["videoCodec"] = c.VideoCodec,
        ["videoQuality"] = c.VideoQuality,
    };

    public static JsonObject JobJson(DownloadJob j) => new()
    {
        ["id"] = j.Id, ["url"] = j.Url, ["state"] = j.State.ToString(), ["file"] = j.FilePath,
        ["total"] = j.Total, ["downloaded"] = j.Downloaded, ["fraction"] = j.Fraction,
        ["speed"] = j.Speed, ["connections"] = j.ActiveConnections, ["error"] = j.Error,
    };

    // ---- validation of request fields
    /// <summary>The http(s) URL in <paramref name="v"/>; null or empty stays as it is, anything else must be absolute http(s).</summary>
    public static string? OptionalHttp(string? v)
    {
        if (string.IsNullOrEmpty(v)) return v;
        if (!Intake.IsHttp(v)) throw new ArgumentException("only http(s) URLs");
        return v;
    }

    /// <summary>The request's required http(s) <c>url</c>.</summary>
    public static string RequiredUrl(JsonObject m) => OptionalHttp((string?)m["url"]) is { Length: > 0 } u ? u : throw new ArgumentException("url missing");

    /// <summary>A local absolute folder, or null when none is given.</summary>
    public static string? OutputDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return null;
        if (!Path.IsPathRooted(dir) || dir.StartsWith(@"\\")) throw new ArgumentException("outputDir must be a local absolute path");
        return dir;
    }

    // ---- requests built by clients
    public static JsonObject Request(string cmd, string? id = null) => id == null ? new() { ["cmd"] = cmd } : new() { ["cmd"] = cmd, ["id"] = id };

    public static JsonObject RemoveRequest(string id, bool deleteFiles) => new() { ["cmd"] = "remove", ["id"] = id, ["deleteFiles"] = deleteFiles };

    public static JsonObject AddRequest(DownloadRequest rq)
    {
        var o = new JsonObject
        {
            ["cmd"] = "add", ["url"] = rq.Url, ["referrer"] = rq.Referrer, ["fileName"] = rq.FileName,
            ["outputDir"] = rq.OutputDir, ["connections"] = rq.Connections, ["audioUrl"] = rq.AudioUrl,
        };
        if (rq.Headers.Count > 0) { var h = new JsonObject(); foreach (var (k, v) in rq.Headers) h[k] = v; o["headers"] = h; }
        return o;
    }

    /// <summary>Reads the fields of an "add" request into a <see cref="DownloadRequest"/>, validating them.</summary>
    public static DownloadRequest ReadAdd(JsonObject m)
    {
        var rq = new DownloadRequest
        {
            Url = RequiredUrl(m), Referrer = (string?)m["referrer"], UserAgent = (string?)m["userAgent"], Cookie = (string?)m["cookie"],
            AudioUrl = OptionalHttp((string?)m["audioUrl"]), FileName = (string?)m["fileName"], OutputDir = OutputDir((string?)m["outputDir"]),
            Connections = (int?)m["connections"] ?? 0, Quality = (int?)m["quality"] is { } q ? Math.Max(0, q) : null,
        };
        if (m["headers"] is JsonObject h)
            foreach (var (k, v) in h) if (v != null) rq.Headers[k] = (string)v!;
        return rq;
    }

    // ---- what the browser may ask for: the commands the extension sends, never an output folder
    static readonly HashSet<string> BrowserCmds = new() { "ping", "add", "addPage", "formats", "streams", "addFormat", "log" };

    /// <summary>Checks a browser request: only the browser commands, and no output folder. False with <c>error</c> when refused.</summary>
    public static bool Sanitize(JsonObject m, out string error)
    {
        error = "";
        var cmd = (string?)m["cmd"];
        if (cmd == null || !BrowserCmds.Contains(cmd)) { error = "command not allowed from the browser"; return false; }
        if (m.ContainsKey("outputDir")) { error = "outputDir not allowed from the browser"; return false; }
        return true;
    }
}
