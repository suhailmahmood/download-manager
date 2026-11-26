namespace EDM.Transfers;

public sealed class DownloadRequest
{
    public required string Url { get; set; }
    public string? Referrer { get; set; }
    public string? UserAgent { get; set; }
    public string? Cookie { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public string? FileName { get; set; }
    /// <summary>Without <see cref="FileName"/>: the file's name without its extension. The extension is the one the download finds (from the server's name for it, the address or the content type).</summary>
    public string? FileStem { get; set; }
    public string? OutputDir { get; set; }
    /// <summary>0 = use configured value for the host.</summary>
    public int Connections { get; set; }
    /// <summary>Cap for this download alone, KB/s. 0 = only the global limit applies.</summary>
    public int SpeedLimitKBps { get; set; }
    /// <summary>
    /// Separate audio stream. When set, <see cref="Url"/> is the video-only stream: both are downloaded
    /// (multi-connection, resumable) and merged into one file with ffmpeg. This is how YouTube-style players
    /// deliver video, and how the browser extension reports them.
    /// </summary>
    public string? AudioUrl { get; set; }
    /// <summary>For an HLS master playlist: the quality to download, the most it may be (see <see cref="HlsPlaylist.Select"/>); 0 for the stream's own best, null for <see cref="EDM.Settings.AppConfig.VideoQuality"/>.</summary>
    public int? Quality { get; set; }
    /// <summary>Set when the download belongs to a batch (numbered links). Lets the UI show one batch alone and notify once.</summary>
    public string? BatchId { get; set; }
    public string? BatchName { get; set; }
    /// <summary>
    /// The output folder belongs to this download alone (a track of a <see cref="AudioUrl"/> pair), so a partial file in it
    /// is resumed whatever final URL it was fetched from. Signed CDN URLs (YouTube) and their redirects differ on every fetch.
    /// </summary>
    public bool PrivateWorkDir { get; set; }

    /// <summary>A separate request with the same values (its own <see cref="Headers"/>), for a new job made from an old one.</summary>
    public DownloadRequest Copy()
    {
        var c = (DownloadRequest)MemberwiseClone();
        c.Headers = new(Headers, StringComparer.OrdinalIgnoreCase);
        return c;
    }
}
