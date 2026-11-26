using System.Text;
using System.Text.Json.Nodes;

namespace EDM.Extraction;

/// <summary>
/// Chooses what to download from yt-dlp's description of a page (the "info dict" JSON): the rows of the quality menu and
/// the request for the row the user clicked. Pure: no process, network or disk. <see cref="PageInfo"/> runs yt-dlp
/// and feeds this module. Formats marked DRM are never selected.
/// </summary>
public static class FormatChooser
{
    public sealed class Result
    {
        public string Title = "";
        public DownloadRequest Request = null!;
        public string Description = "";
        /// <summary>Set when the audio track the user asked for was not found and another one was used.</summary>
        public string? Warning;
    }

    /// <summary>One row of the quality menu. <see cref="Id"/> is a yt-dlp format id, or <see cref="AudioId"/>.</summary>
    public sealed record Choice(string Id, string Label, bool AudioOnly);

    /// <summary>The <see cref="Choice.Id"/> of the audio-only row.</summary>
    public const string AudioId = "audio";

    /// <summary>The format id Wistia gives the uploader's untouched file.</summary>
    const string OriginalId = "original";

    sealed record Fmt(string Url, string Ext, string VCodec, string ACodec, int Width, int Height, double Tbr, string Protocol, long Size, Dictionary<string, string> Headers, string Id, double Fps,
        bool MaybeVideo = false, bool MaybeAudio = false, int LangPref = 0, string Tags = "")
    {
        // yt-dlp leaves vcodec/acodec null when it does not know them (Facebook "sd"/"hd" are muxed H.264 + AAC files)
        public bool HasVideo => (VCodec != "none" && VCodec != "") || MaybeVideo;
        public bool HasAudio => (ACodec != "none" && ACodec != "") || MaybeAudio;
        public bool IsHls => Protocol.StartsWith("m3u8");
        public bool IsPlainHttp => Protocol is "https" or "http";
        /// <summary>The quality the picture is known by: its short side (a 1080x1920 portrait video is 1080p), its height when the width is unknown.</summary>
        public int ShortSide => Width > 0 && Height > 0 ? Math.Min(Width, Height) : Height;
    }

    /// <summary>
    /// YouTube tags each audio stream URL with xtags (acont=original / dubbed-auto, lang=..). Keeps just those two, in a fixed order,
    /// so the player's tag and yt-dlp's compare equal.
    /// </summary>
    public static string NormalizeTags(string? xtags) =>
        string.Join(":", (xtags ?? "").Split(':').Where(p => p.StartsWith("acont=") || p.StartsWith("lang=")).OrderBy(p => p, StringComparer.Ordinal));

    /// <summary>"" (the original track) is the default ranking; only a named track needs matching.</summary>
    static string? TagsOrNull(string? audioTags) => string.IsNullOrEmpty(audioTags) ? null : NormalizeTags(audioTags);

    /// <summary>Higher = more likely the video's original audio track. YouTube lists AI-dubbed tracks next to it; yt-dlp marks the original "(default)" / language_preference 10.</summary>
    static int LangScore(JsonObject f)
    {
        int s = (int)Math.Round((double?)f["language_preference"] ?? 0);
        var note = ((string?)f["format_note"] ?? "").ToLowerInvariant();
        if (note.Contains("original")) s += 20;
        if (note.Contains("default")) s += 10;
        if (note.Contains("dubbed")) s -= 20;
        return s;
    }

    static List<Fmt> ParseFormats(JsonObject d)
    {
        var topHeaders = ReadHeaders(d["http_headers"]);
        var fmts = new List<Fmt>();
        foreach (var n in d["formats"]?.AsArray() ?? new JsonArray())
        {
            if (n is not JsonObject f) continue;
            var url = (string?)f["url"];
            if (string.IsNullOrEmpty(url)) continue;
            if (f["has_drm"] is JsonValue dv && dv.TryGetValue<bool>(out var drm) && drm) continue;
            if (f["drm"] != null) continue;
            var proto = (string?)f["protocol"] ?? "https";
            var ext = (string?)f["ext"] ?? "";
            if (ext == "mhtml" || proto is "mhtml" or "rtmp" or "rtsp") continue;
            string? vc = (string?)f["vcodec"], ac = (string?)f["acodec"];
            bool videoExt = ext is "mp4" or "webm" or "mov" or "mkv" or "m4v" or "flv" or "3gp";
            bool maybeV = vc == null && videoExt;
            bool maybeA = ac == null && (vc == null ? videoExt : vc == "none");
            double tbr = (double?)f["tbr"] ?? 0;
            long size = (long?)f["filesize"] ?? (long?)f["filesize_approx"] ?? 0;
            if (size <= 0 && tbr > 0 && (double?)d["duration"] is double dur and > 0) size = (long)(tbr * 1000 / 8 * dur); // estimate
            fmts.Add(new Fmt(url, ext, vc ?? "", ac ?? "", (int?)f["width"] ?? 0, (int?)f["height"] ?? 0,
                tbr, proto, size,
                ReadHeaders(f["http_headers"], topHeaders), (string?)f["format_id"] ?? "", (double?)f["fps"] ?? 0, maybeV, maybeA, LangScore(f),
                NormalizeTags(Uri.TryCreate(url, UriKind.Absolute, out var u) ? System.Web.HttpUtility.ParseQueryString(u.Query)["xtags"] : null)));
        }
        if (fmts.Count == 0) throw new InvalidOperationException("no downloadable (non-DRM) video found on this page");
        return fmts;
    }

    // codec preference (AppConfig.VideoCodec): "compat" = H.264 first (plays everywhere, mp4), "small" = AV1 first (smallest files)
    static int CodecRank(Fmt f, string codec)
    {
        int avc = f.VCodec.StartsWith("avc1") || (f.VCodec == "" && f.MaybeVideo && f.Ext == "mp4") ? 1 : 0, vp9 = f.VCodec.StartsWith("vp9") || f.VCodec.StartsWith("vp09") ? 1 : 0, av1 = f.VCodec.StartsWith("av01") ? 1 : 0;
        return codec == AppConfig.CodecSmall ? av1 * 3 + vp9 * 2 + avc : avc * 3 + vp9 * 2 + av1;
    }
    static int ProtoRank(Fmt f) => f.IsPlainHttp ? 2 : 1;

    static int AudioCodecRank(Fmt f, string codec) => codec == AppConfig.CodecSmall ? (f.ACodec.StartsWith("opus") ? 1 : 0) : (f.Ext == "m4a" ? 1 : 0);

    static bool IsAudioStream(Fmt f) => f.HasAudio && !f.HasVideo && !f.Id.EndsWith("-drc");

    /// <summary>
    /// THE audio ranking, used by every path (menu row, clicked row, audio-only row, default pick, audio-only page):
    /// the track the player selected, then plain HTTP(S) over HLS (HLS segments get refused partway through), then the
    /// original / default track, then the codec setting
    /// ("compat": m4a, which muxes into mp4; "small": Opus, the most efficient), then bitrate.
    /// </summary>
    static Fmt? BestAudio(List<Fmt> fmts, string? tags, string codec) =>
        fmts.Where(IsAudioStream)
            .OrderByDescending(a => tags != null && a.Tags == tags).ThenByDescending(ProtoRank).ThenByDescending(a => a.LangPref)
            .ThenByDescending(a => AudioCodecRank(a, codec)).ThenByDescending(a => a.Tbr).FirstOrDefault();

    /// <summary>The audio that goes with a video format: none when the video already carries sound.</summary>
    static Fmt? AudioFor(List<Fmt> fmts, Fmt video, string? tags, string codec) => video.HasAudio ? null : BestAudio(fmts, tags, codec);

    static string OutExt(Fmt video, Fmt? audio)
    {
        if (audio != null) return video.Ext == "mp4" && audio.Ext == "m4a" ? "mp4" : "mkv";
        if (video.IsHls) return "ts";
        return video.Ext.Length > 0 ? video.Ext : "mp4";
    }

    /// <summary>The rows of the quality menu: one per quality (<see cref="Fmt.ShortSide"/>, so a 1080x1920 portrait video is 1080p, as YouTube names it) and frame rate (best codec for it), the uploader's original file as a row of its own when the site has one, then one audio-only row. Sizes use the same audio that choosing the row downloads.</summary>
    public static (string Title, List<Choice> Items) ListChoices(JsonObject d, string codec, string? audioTags = null)
    {
        var tags = TagsOrNull(audioTags);
        var fmts = ParseFormats(d);
        var items = new List<(int Quality, int Fps, Choice C)>();
        // The uploader's untouched file (Wistia names it "original") is far larger than the renditions at the same height: its own last row, so it does not hide the 2160p one
        var video = fmts.Where(f => f.HasVideo).ToList();
        var original = video.Count > 1 ? video.FirstOrDefault(f => f.Id == OriginalId) : null;
        var groups = video.Where(f => f != original).GroupBy(f => (Quality: f.ShortSide, Fps: f.Fps >= 45 ? 60 : 30, Id: f.ShortSide > 0 ? "" : f.Id)); // unknown size: one row per format
        foreach (var g in groups)
        {
            var v = g.OrderByDescending(ProtoRank).ThenByDescending(f => CodecRank(f, codec)).ThenByDescending(f => f.Tbr).First();
            var a = AudioFor(fmts, v, tags, codec);
            long size = (v.Size > 0 ? v.Size : 0) + (a?.Size ?? 0);
            var name = v.ShortSide > 0 ? v.ShortSide + "p" + (v.Fps >= 45 ? ((int)Math.Round(v.Fps)).ToString() : "") : v.Id;
            var label = $"{name} · {OutExt(v, a).ToUpperInvariant()}" + (v.ShortSide >= 720 && v.VCodec.Length > 0 ? " · " + CodecName(v) : "") + (size > 0 ? " · ~" + JobText.Size(size) : "");
            items.Add((g.Key.Quality, g.Key.Fps, new Choice(v.Id, label, false)));
        }
        var rows = items.OrderByDescending(i => i.Quality).ThenByDescending(i => i.Fps).Select(i => i.C).ToList();
        if (original != null)
            rows.Add(new Choice(original.Id, "Original upload" + (original.ShortSide > 0 ? " · " + original.ShortSide + "p" : "") + " · " + original.Ext.ToUpperInvariant() + (original.Size > 0 ? " · ~" + JobText.Size(original.Size) : ""), false));
        var aud = BestAudio(fmts, tags, codec);
        if (aud != null) rows.Add(new Choice(AudioId, "Audio only · " + aud.Ext.ToUpperInvariant() + (aud.Size > 0 ? " · ~" + JobText.Size(aud.Size) : ""), true));
        return (CleanTitle((string?)d["title"] ?? "video"), rows);
    }

    static string CodecName(Fmt f) => f.VCodec.StartsWith("avc1") ? "H.264" : f.VCodec.StartsWith("av01") ? "AV1" : f.VCodec.StartsWith("vp9") || f.VCodec.StartsWith("vp09") ? "VP9" : f.VCodec.Split('.')[0];

    /// <summary>
    /// The download for a menu row (<paramref name="formatId"/>: a yt-dlp format id or <see cref="AudioId"/>), or, when it is null,
    /// the best quality available, at most <paramref name="maxQuality"/>p when that is above 0 (see <see cref="Capped"/>).
    /// </summary>
    public static Result Choose(JsonObject d, string pageUrl, int connections, string codec, string? formatId, string? audioTags = null, int maxQuality = 0)
    {
        var tags = TagsOrNull(audioTags);
        var title = CleanTitle((string?)d["title"] ?? "video");
        var fmts = ParseFormats(d);

        if (formatId != null)
        {
            if (formatId == AudioId)
            {
                var best = BestAudio(fmts, tags, codec) ?? throw new InvalidOperationException("no audio-only stream on this page");
                return Warn(Build(title, pageUrl, connections, best, null), tags, best);
            }
            var pick = fmts.FirstOrDefault(f => f.Id == formatId && f.HasVideo) ?? throw new InvalidOperationException("that quality is no longer available");
            var au = AudioFor(fmts, pick, tags, codec);
            return Warn(Build(title, pageUrl, connections, pick, au), tags, au);
        }

        var videos = fmts.Where(f => f.HasVideo).ToList();
        // under a cap the uploader's untouched file (Wistia's "original") is left out: it would beat the rendition of its size on bit rate
        if (maxQuality > 0 && videos.Count > 0) videos = Capped(videos.Count > 1 ? videos.Where(f => f.Id != OriginalId).ToList() : videos, maxQuality);
        var combined = videos.Where(f => f.HasAudio).ToList();

        Fmt? bestV = videos.Where(f => !f.HasAudio).OrderByDescending(f => f.Height).ThenByDescending(ProtoRank).ThenByDescending(f => CodecRank(f, codec)).ThenByDescending(f => f.Tbr).FirstOrDefault();
        Fmt? bestC = combined.OrderByDescending(f => f.Height).ThenByDescending(ProtoRank).ThenByDescending(f => f.Tbr).FirstOrDefault();

        Fmt video; Fmt? audio = null;
        if (bestC != null && (bestV == null || bestC.Height >= bestV.Height || !fmts.Any(IsAudioStream))) video = bestC;
        else if (bestV != null) { video = bestV; audio = BestAudio(fmts, tags, codec); }
        else { video = BestAudio(fmts, tags, codec) ?? fmts[0]; }
        return Warn(Build(title, pageUrl, connections, video, audio), tags, audio);
    }

    /// <summary>
    /// The videos of the largest quality (<see cref="Fmt.ShortSide"/>) at most <paramref name="max"/>, else of the smallest one above it.
    /// Videos of unknown size are left out; when no video has a size, the quality cannot be judged and <see cref="QualityUnknownException"/> is thrown.
    /// </summary>
    static List<Fmt> Capped(List<Fmt> videos, int max)
    {
        var sized = videos.Where(f => f.ShortSide > 0).ToList();
        if (sized.Count == 0) throw new QualityUnknownException();
        var under = sized.Where(f => f.ShortSide <= max).ToList();
        var side = under.Count > 0 ? under.Max(f => f.ShortSide) : sized.Min(f => f.ShortSide);
        return sized.Where(f => f.ShortSide == side).ToList();
    }

    static Result Warn(Result r, string? tags, Fmt? audio)
    {
        if (tags != null && audio != null && audio.Tags != tags) r.Warning = "The audio track selected in the player was not found; the original track was used.";
        return r;
    }

    static Result Build(string title, string pageUrl, int connections, Fmt video, Fmt? audio)
    {
        var outExt = OutExt(video, audio);
        var headers = new Dictionary<string, string>(video.Headers, StringComparer.OrdinalIgnoreCase);
        var rq = new DownloadRequest
        {
            Url = video.Url,
            AudioUrl = audio?.Url,
            FileName = Sanitize(title) + "." + outExt,
            Referrer = pageUrl,
            Headers = headers,
        };
        if (connections > 0) rq.Connections = connections;
        var desc = $"{(video.ShortSide > 0 ? video.ShortSide + "p " : "")}{video.VCodec.Split('.')[0]}" + (audio != null ? $" + {audio.ACodec.Split('.')[0]}" : "");
        return new Result { Title = title, Request = rq, Description = desc.Trim() };
    }

    // Facebook (and similar) page titles look like "24K views · 4.6K reactions | The real title | Page name".
    static readonly System.Text.RegularExpressions.Regex StatsSegment = new(
        @"^\s*(?:[\d.,]+\s?[KMB]?\s+(?:views?|plays?|reactions?|likes?|comments?|shares?)\s*(?:·|•|$)\s*)+$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Drops leading engagement-count segments ("24K views · 4.6K reactions |") from a page title. Returns the title unchanged when nothing else would be left.</summary>
    public static string CleanTitle(string title)
    {
        var parts = title.Split('|');
        int skip = 0;
        while (skip < parts.Length - 1 && StatsSegment.IsMatch(parts[skip])) skip++;
        if (skip == 0) return title;
        var rest = string.Join("|", parts.Skip(skip)).Trim();
        return rest.Length == 0 ? title : rest;
    }

    public static string Sanitize(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(Array.IndexOf(bad, c) >= 0 || c < 32 ? '_' : c);
        var r = sb.ToString().Trim().TrimEnd('.');
        if (r.Length > 120) r = Naming.Cut(r, 120).TrimEnd();
        return r.Length == 0 ? "video" : Naming.Unreserve(r);
    }

    internal static Dictionary<string, string> ReadHeaders(JsonNode? n, Dictionary<string, string>? fallback = null)
    {
        var r = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (n is JsonObject o) foreach (var kv in o) if (kv.Value is JsonValue v && v.TryGetValue<string>(out var s)) r[kv.Key] = s;
        if (r.Count == 0 && fallback != null) foreach (var kv in fallback) r[kv.Key] = kv.Value;
        // Host and Content-Length etc. must be computed per request
        foreach (var k in new[] { "Host", "Content-Length", "Range" }) r.Remove(k);
        return r;
    }
}

/// <summary>A quality was asked for, but the page lists no video size to compare with it. The browser extension reacts by showing the quality menu.</summary>
public sealed class QualityUnknownException : InvalidOperationException
{
    public QualityUnknownException() : base("This page does not say the size of its videos; pick a quality from the menu.") { }
}
