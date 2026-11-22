namespace EDM.ExternalTools;

/// <summary>Locating helper programs (ffmpeg, yt-dlp, deno).</summary>
public static class Tools
{
    /// <summary>First <paramref name="exe"/> found in a PATH folder, or null.</summary>
    public static string? FindOnPath(string exe)
    {
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            try { var p = Path.Combine(d.Trim().Trim('"'), exe); if (File.Exists(p)) return p; } catch { }
        return null;
    }

    /// <summary>The helper to run: the configured path if that file exists, else one beside the app, else one on PATH; null when none.</summary>
    public static string? Find(string configured, string exe)
    {
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;
        var beside = Path.Combine(AppContext.BaseDirectory, exe);
        return File.Exists(beside) ? beside : FindOnPath(exe);
    }
}
