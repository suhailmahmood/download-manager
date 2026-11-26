using System.Globalization;

namespace EDM.Downloads;

/// <summary>
/// The one place that turns sizes, speeds, times and job state into display text. The list, the progress window, the
/// tray and the command line all show these strings, so a size or a status reads the same everywhere. Callers pick the
/// pieces they need; none of them formats a number itself.
/// </summary>
public static class JobText
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    /// <summary>
    /// A byte count with a precision that grows with the unit: whole bytes, whole KB, up to one decimal for MB, up to two for GB,
    /// trailing zeros dropped (932 MB, 1.5 GB; 1 KB = 1024 bytes). Negative counts read as 0 B.
    /// </summary>
    public static string Size(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.##", Inv) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.#", Inv) + " MB",
        >= 1L << 10 => (bytes / 1024.0).ToString("0", Inv) + " KB",
        > 0 => bytes + " B",
        _ => "0 B",
    };

    /// <summary>A transfer rate in bytes per second, e.g. "1.5 MB/s".</summary>
    public static string Speed(double bytesPerSecond) => Size((long)Math.Max(0, bytesPerSecond)) + "/s";

    /// <summary>"12 MB of 40.5 MB" when the total is known, otherwise just what has arrived.</summary>
    public static string Progress(long downloaded, long total) => total > 0 ? $"{Size(downloaded)} of {Size(total)}" : Size(downloaded);

    /// <summary>
    /// Time left for the rest of the download, "" when it cannot be told: the total is unknown, or the speed is too low
    /// to give a meaningful figure (1 byte/s or less).
    /// </summary>
    public static string Eta(long downloaded, long total, double bytesPerSecond)
    {
        if (total <= 0 || bytesPerSecond <= 1) return "";
        return Duration(TimeSpan.FromSeconds(Math.Ceiling(Math.Max(0, total - downloaded) / bytesPerSecond)));
    }

    /// <summary>"1h 5m", "3m 20s" or "12s".</summary>
    public static string Duration(TimeSpan t)
    {
        if (t < TimeSpan.Zero) t = TimeSpan.Zero;
        return t.TotalHours >= 1 ? $"{(int)t.TotalHours}h {t.Minutes}m" : t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.Seconds}s";
    }

    /// <summary>A fraction as a whole percent ("42%"), "?" when the progress is unknown (negative).</summary>
    public static string Percent(double fraction) => fraction >= 0 ? (fraction * 100).ToString("0", Inv) + "%" : "?";

    /// <summary>"1 connection" / "3 connections".</summary>
    public static string Connections(int n) => $"{n} {(n == 1 ? "connection" : "connections")}";

    /// <summary>One-word-or-so summary of where the job is, for the list's Status column and the progress window.</summary>
    public static string Status(JobState state, double fraction, bool live, bool sizeUnverified) => state switch
    {
        JobState.Queued => "Queued",
        JobState.Probing => "Connecting…",
        JobState.Downloading => live ? "Recording live stream" : fraction >= 0 ? Percent(fraction) : "Downloading",
        JobState.Finalizing => "Processing…",
        JobState.Completed => sizeUnverified ? "Completed · may be incomplete" : "Completed",
        JobState.Paused => fraction >= 0 ? $"Paused · {Percent(fraction)}" : "Paused",
        JobState.Failed => "Failed",
        _ => "",
    };

    public static string Status(DownloadJob j) => Status(j.State, j.Fraction, j.IsLive, j.SizeUnverified);

    /// <summary>
    /// The secondary line under a job: the error for a failed job that has one, otherwise how much has arrived, and
    /// while downloading the speed, time left and open connections.
    /// </summary>
    public static string Detail(JobState state, long downloaded, long total, double bytesPerSecond, int connections, string? error)
    {
        if (state == JobState.Failed && !string.IsNullOrEmpty(error)) return error;
        var parts = new List<string>();
        if (total > 0 || downloaded > 0) parts.Add(Progress(downloaded, total));
        if (state == JobState.Downloading)
        {
            if (bytesPerSecond > 0) parts.Add(Speed(bytesPerSecond));
            var eta = Eta(downloaded, total, bytesPerSecond);
            if (eta != "") parts.Add(eta + " left");
            if (connections > 0) parts.Add(Connections(connections));
        }
        return string.Join("  ·  ", parts);
    }

    public static string Detail(DownloadJob j) => Detail(j.State, j.Downloaded, j.Total, j.Speed, j.ActiveConnections, j.Error);

    /// <summary>The name a job shows: its file's name once known, else the requested file name or stem, else the last segment of the URL (or its host).</summary>
    public static string Name(DownloadJob j)
    {
        if (!string.IsNullOrEmpty(j.FilePath)) return Path.GetFileName(j.FilePath);
        if (!string.IsNullOrWhiteSpace(j.Request.FileName)) return j.Request.FileName!;
        if (!string.IsNullOrWhiteSpace(j.Request.FileStem)) return j.Request.FileStem!;
        try
        {
            var u = new Uri(j.Url);
            var seg = Naming.LastSegment(u);
            return string.IsNullOrEmpty(seg) ? u.Host : seg;
        }
        catch { return j.Url; }
    }

    /// <summary>A UTC time as local date and time, e.g. "Mar 5, 2:07 PM"; the year is added when it is not the current one.</summary>
    public static string Stamp(DateTime utc) => Stamp(utc, DateTime.Now, CultureInfo.CurrentCulture);

    internal static string Stamp(DateTime utc, DateTime now, IFormatProvider culture)
    {
        var t = utc.ToLocalTime();
        return t.ToString(t.Year == now.Year ? "MMM d, h:mm tt" : "MMM d, yyyy, h:mm tt", culture);
    }

    /// <summary>The Segoe Fluent Icons glyph for a file name, picked by its extension: video, audio, archive, installer, document or picture.</summary>
    public static string Glyph(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".mp4" or ".mkv" or ".avi" or ".mov" or ".webm" or ".flv" or ".wmv" or ".m4v" or ".ts" or ".m3u8" or ".mpd" => "\uE714",
        ".mp3" or ".m4a" or ".aac" or ".flac" or ".wav" or ".ogg" or ".opus" => "\uE8D6",
        ".zip" or ".rar" or ".7z" or ".gz" or ".tar" or ".xz" or ".bz2" => "\uF012",
        ".exe" or ".msi" or ".msix" or ".iso" or ".apk" => "\uE756",
        ".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx" or ".txt" => "\uE8A5",
        ".jpg" or ".jpeg" or ".png" or ".gif" or ".webp" or ".bmp" => "\uEB9F",
        _ => "\uE8A5",
    };
}
