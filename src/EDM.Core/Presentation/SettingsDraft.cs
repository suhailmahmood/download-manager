using System.Text.Json.Nodes;

namespace EDM.Presentation;

/// <summary>
/// The engine settings being edited in the Settings window, before Save: download folder, connections, parallel downloads,
/// speed limit, file time, keep awake and the three helper tools. It checks the folder and commits
/// the result as one <see cref="DownloadManager.ChangeConfig"/> change, the same path IPC and the CLI take. No UI types.
/// </summary>
public sealed class SettingsDraft
{
    /// <summary>The fields as typed. A number that does not parse leaves its setting unchanged; the config clamps the rest.</summary>
    public string Connections { get; set; }
    public string MaxConcurrentJobs { get; set; }
    public string SpeedLimitKBps { get; set; }
    public string DownloadDir { get; set; }
    public bool UseServerFileTime { get; set; }
    public bool KeepAwake { get; set; }
    public ManagedTool Ffmpeg { get; }
    public ManagedTool YtDlp { get; }
    public ManagedTool Deno { get; }

    /// <summary>A draft holding <paramref name="current"/>'s values; each tool's source is picked from its saved path.</summary>
    public SettingsDraft(AppConfig current, ManagedTool ffmpeg, ManagedTool ytdlp, ManagedTool deno)
    {
        Connections = current.Connections.ToString();
        MaxConcurrentJobs = current.MaxConcurrentJobs.ToString();
        SpeedLimitKBps = current.SpeedLimitKBps.ToString();
        DownloadDir = current.DownloadDir;
        UseServerFileTime = current.UseServerFileTime;
        KeepAwake = current.KeepAwake;
        (Ffmpeg, YtDlp, Deno) = (ffmpeg, ytdlp, deno);
        ffmpeg.Choose(current.FfmpegPath);
        ytdlp.Choose(current.YtDlpPath);
        deno.Choose(current.DenoPath);
    }

    /// <summary>A draft of <paramref name="current"/> with the real tools.</summary>
    public static SettingsDraft Of(AppConfig current) => new(current, ManagedTool.Ffmpeg(), ManagedTool.YtDlp(), ManagedTool.Deno());

    // ---- download folder

    /// <summary>Why <paramref name="text"/> cannot be the download folder, or null when it can; <paramref name="full"/> is it with environment variables expanded.</summary>
    public static string? CheckDir(string text, out string full)
    {
        full = Environment.ExpandEnvironmentVariables(text.Trim());
        if (full.Length == 0) return "Enter a folder.";
        if (full.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || full.IndexOfAny(new[] { '*', '?', '<', '>', '|', '"' }) >= 0
            || full.LastIndexOf(':') > 1) return "That path has characters Windows does not allow.";
        if (!Path.IsPathFullyQualified(full)) return @"Use a full path such as C:\Downloads.";
        var root = Path.GetPathRoot(full) ?? "";
        if (!root.StartsWith(@"\\") && !Directory.Exists(root)) return $"Drive {root} does not exist.";
        return null;
    }

    /// <summary>
    /// <see cref="CheckDir"/> for the folder box of a new download or batch, where an empty box means the configured download
    /// folder: then there is no error and <paramref name="full"/> is "".
    /// </summary>
    public static string? CheckTargetDir(string text, out string full)
    {
        if (string.IsNullOrWhiteSpace(text)) { full = ""; return null; }
        return CheckDir(text, out full);
    }

    /// <summary>The note under the folder box: an error (Save is refused), a hint that the folder will be created, or "" for none.</summary>
    public (string Text, bool Error) DirNote()
    {
        if (CheckDir(DownloadDir, out var full) is { } err) return (err, true);
        return (Directory.Exists(full) ? "" : "This folder does not exist yet. EDM creates it when a download starts.", false);
    }

    // ---- commit

    /// <summary>
    /// The settings change this draft stands for, in the "setConfig" shape. A tool whose chosen source has no file (a local copy
    /// with no file picked) is left out, so the setting saved last time stays; EDM's own copy is saved even before it is
    /// downloaded (<see cref="ToolAutoUpdate"/> downloads it; until then EDM runs what <see cref="Tools.Find"/> falls back to).
    /// Throws <see cref="ArgumentException"/> when the folder is not valid.
    /// </summary>
    public JsonObject Change()
    {
        if (CheckDir(DownloadDir, out var dir) is { } err) throw new ArgumentException(err);
        var c = new JsonObject
        {
            ["downloadDir"] = dir,
            ["useServerFileTime"] = UseServerFileTime,
            ["keepAwake"] = KeepAwake,
        };
        if (int.TryParse(Connections, out var n)) c["connections"] = n;
        if (int.TryParse(MaxConcurrentJobs, out n)) c["maxConcurrentJobs"] = n;
        if (int.TryParse(SpeedLimitKBps, out n)) c["speedLimitKBps"] = n;
        foreach (var (tool, key) in new[] { (Ffmpeg, "ffmpegPath"), (YtDlp, "ytdlpPath"), (Deno, "denoPath") })
            if (tool.Effective != null || tool.Source == ToolSource.Own) c[key] = tool.Configured;
        return c;
    }

    /// <summary>Applies and saves the draft through <paramref name="mgr"/>. Throws when a value is refused (nothing changes) or the save fails.</summary>
    public void Commit(DownloadManager mgr) => mgr.ChangeConfig(Change());
}
