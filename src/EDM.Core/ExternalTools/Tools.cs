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

    /// <summary>
    /// The helper to run: the configured file if it exists, else the copy on PATH (an empty setting means PATH; a configured
    /// file that is missing, such as EDM's own copy not downloaded yet, falls back to it); null when neither has one.
    /// </summary>
    public static string? Find(string configured, string exe) =>
        !string.IsNullOrWhiteSpace(configured) && File.Exists(configured) ? configured : FindOnPath(exe);
}
