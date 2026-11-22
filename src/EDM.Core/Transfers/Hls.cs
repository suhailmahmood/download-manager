using System.Globalization;
using System.Text.RegularExpressions;

namespace EDM.Transfers;

/// <summary>One EXT-X-STREAM-INF entry of a master playlist. <see cref="AudioGroup"/>: the AUDIO attribute, naming the renditions that go with it.</summary>
sealed record HlsVariant(Uri Url, long Bandwidth, long AverageBandwidth, int Width, int Height, double Fps, string? AudioGroup);
sealed class HlsPlaylist
{
    public bool IsMaster;
    public List<HlsVariant> Variants = new();
    /// <summary>EXT-X-MEDIA audio renditions that are separate playlists: group, playlist, default flag.</summary>
    public List<(string Group, Uri Url, bool Default)> AudioMedia = new();
    public MediaSegment? Map;
    public List<MediaSegment> Segments = new();
    public bool Ended;
    public double TargetDuration = 6;

    /// <summary>
    /// The variant for a quality of <paramref name="quality"/>p: the largest picture whose short side (<see cref="ShortSide"/>) is at most
    /// <paramref name="quality"/>, else the smallest one above it, the highest bandwidth among equals. Variants of unknown size count only
    /// when no variant has one. 0: the highest bandwidth overall.
    /// </summary>
    public HlsVariant? Select(int quality)
    {
        IEnumerable<HlsVariant> pool = Variants;
        var sized = Variants.Where(v => ShortSide(v) > 0).ToList();
        if (quality > 0 && sized.Count > 0)
        {
            var under = sized.Where(v => ShortSide(v) <= quality).ToList();
            var side = under.Count > 0 ? under.Max(ShortSide) : sized.Min(ShortSide);
            pool = sized.Where(v => ShortSide(v) == side);
        }
        return pool.OrderByDescending(v => v.Bandwidth).FirstOrDefault();
    }

    /// <summary>The quality a picture is known by: its short side (a 1080x1920 portrait video is 1080p), its height when the width is unknown.</summary>
    public static int ShortSide(HlsVariant v) => v.Width > 0 && v.Height > 0 ? Math.Min(v.Width, v.Height) : v.Height;

    /// <summary>The audio rendition (a separate playlist) that goes with <paramref name="v"/>, if its AUDIO group has one.</summary>
    public Uri? AudioFor(HlsVariant v) =>
        v.AudioGroup == null ? null : AudioMedia.Where(m => m.Group == v.AudioGroup).OrderByDescending(m => m.Default).Select(m => m.Url).FirstOrDefault();
}

static partial class Hls
{
    /// <summary>The probe's content type or address says HLS playlist (<see cref="LooksLikePlaylist"/> checks the body).</summary>
    public static bool IsPlaylist(ProbeResult p) =>
        p.ContentType is { } ct && (ct.Contains("mpegurl", StringComparison.OrdinalIgnoreCase))
        || p.FinalUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase);

    public static bool LooksLikePlaylist(string text) => text.StartsWith("#EXTM3U");

    [GeneratedRegex("([A-Z0-9_-]+)=(\"[^\"]*\"|[^,]*)")]
    private static partial Regex AttrRx();

    static Dictionary<string, string> Attrs(string s)
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in AttrRx().Matches(s)) d[m.Groups[1].Value] = m.Groups[2].Value.Trim('"');
        return d;
    }

    static (long len, long? off) ParseRange(string s)
    {
        var p = s.Split('@');
        return (long.Parse(p[0], CultureInfo.InvariantCulture), p.Length > 1 ? long.Parse(p[1], CultureInfo.InvariantCulture) : null);
    }

    static byte[]? ParseIv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        s = s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? s[2..] : s;
        s = s.PadLeft(32, '0');
        return Convert.FromHexString(s);
    }

    public static HlsPlaylist Parse(string text, Uri baseUri)
    {
        var pl = new HlsPlaylist();
        long seq = 0, nextOffset = 0;
        HlsKey? key = null;
        (long len, long? off)? br = null;
        HlsVariantAttrs? pending = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (line.StartsWith('#'))
            {
                if (line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal))
                {
                    pl.IsMaster = true;
                    pending = ReadVariantAttrs(Attrs(line[18..]));
                }
                else if (line.StartsWith("#EXT-X-MEDIA:", StringComparison.Ordinal))
                {
                    var a = Attrs(line[13..]);
                    if (a.TryGetValue("TYPE", out var t) && t == "AUDIO" && a.TryGetValue("GROUP-ID", out var g) && a.TryGetValue("URI", out var mu))
                        pl.AudioMedia.Add((g, new Uri(baseUri, mu), a.TryGetValue("DEFAULT", out var df) && df == "YES"));
                }
                else if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal)) seq = long.Parse(line[22..], CultureInfo.InvariantCulture);
                else if (line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal)) pl.Ended = true;
                else if (line.StartsWith("#EXT-X-TARGETDURATION:", StringComparison.Ordinal)) pl.TargetDuration = double.Parse(line[22..], CultureInfo.InvariantCulture);
                else if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
                {
                    var a = Attrs(line[11..]);
                    if (AttrRx().Matches(line[11..]).Count(x => x.Groups[1].Value.Equals("METHOD", StringComparison.OrdinalIgnoreCase)) != 1 || !a.TryGetValue("METHOD", out var m))
                        throw new NotSupportedException("HLS key tag without a single METHOD is not supported");
                    if (m == "NONE") key = null;
                    else if (m != "AES-128") throw new NotSupportedException($"HLS encryption {m} is not supported");
                    else if (a.TryGetValue("KEYFORMAT", out var kf) && kf != "identity") throw new NotSupportedException($"HLS key format {kf} is not supported");
                    else if (!a.TryGetValue("URI", out var u) || !Uri.TryCreate(baseUri, u, out var ku) || ku.Scheme is not ("http" or "https"))
                        throw new NotSupportedException("HLS AES-128 key without an http(s) URI is not supported");
                    else key = new HlsKey { Uri = ku.ToString(), Iv = a.TryGetValue("IV", out var iv) ? ParseIv(iv) : null };
                }
                else if (line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal))
                {
                    var a = Attrs(line[11..]);
                    var seg = new MediaSegment { Url = new Uri(baseUri, a["URI"]), Key = null, Seq = -1 };
                    if (a.TryGetValue("BYTERANGE", out var r)) { var (l, o) = ParseRange(r); seg.Length = l; seg.Offset = o ?? 0; }
                    pl.Map = seg;
                }
                else if (line.StartsWith("#EXT-X-BYTERANGE:", StringComparison.Ordinal)) br = ParseRange(line[17..]);
                continue;
            }
            // URI line
            if (pending is { } pv)
            {
                pending = null;
                pl.Variants.Add(new HlsVariant(new Uri(baseUri, line), pv.Bandwidth, pv.AverageBandwidth, pv.Width, pv.Height, pv.Fps, pv.AudioGroup));
                continue;
            }
            var s = new MediaSegment { Url = new Uri(baseUri, line), Key = key, Seq = seq++ };
            if (br is { } r2)
            {
                s.Length = r2.len; s.Offset = r2.off ?? nextOffset; nextOffset = s.Offset.Value + r2.len; br = null;
            }
            pl.Segments.Add(s);
        }
        return pl;
    }

    /// <summary>
    /// The quality menu of a stream the browser found: one row per quality of the master playlist at <paramref name="rq"/>
    /// (<c>Id</c> is the quality, the short side of the picture, also the row's label, and the value for <see cref="DownloadRequest.Quality"/>), best first. Null when the URL is not a master
    /// playlist with sizes, so there is nothing to choose.
    /// </summary>
    internal static async Task<List<(string Id, string Label)>?> QualitiesAsync(DownloadRequest rq, CancellationToken ct)
    {
        var uri = new Uri(rq.Url);
        var text = Text(await SegmentTracks.FetchAsync(rq, uri, null, null, ct).ConfigureAwait(false));
        if (!LooksLikePlaylist(text.TrimStart('\uFEFF', ' ', '\r', '\n'))) return null;
        var pl = Parse(text, uri);
        var rows = pl.Variants.Where(v => v.Height > 0).GroupBy(HlsPlaylist.ShortSide).Select(g => g.OrderByDescending(v => v.Bandwidth).First())
            .OrderByDescending(HlsPlaylist.ShortSide).ToList();
        if (rows.Count == 0) return null;
        // The playlist has no file size: it is the variant's average bit rate times its length, so each row's own playlist is read.
        var sizes = await Task.WhenAll(rows.Select(v => EstimateSizeAsync(rq, v, ct))).ConfigureAwait(false);
        return rows.Select((v, i) => (HlsPlaylist.ShortSide(v).ToString(CultureInfo.InvariantCulture),
            $"{HlsPlaylist.ShortSide(v)}p" + (v.Fps > 30 ? $" {Math.Round(v.Fps)} fps" : "") + (sizes[i] > 0 ? " · ~" + JobText.Size(sizes[i]) : ""))).ToList();
    }

    static async Task<long> EstimateSizeAsync(DownloadRequest rq, HlsVariant v, CancellationToken ct)
    {
        long rate = v.AverageBandwidth > 0 ? v.AverageBandwidth : v.Bandwidth;
        if (rate <= 0) return 0;
        try
        {
            double secs = 0;
            foreach (Match m in ExtInfRx().Matches(Text(await SegmentTracks.FetchAsync(rq, v.Url, null, null, ct).ConfigureAwait(false))))
                secs += double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            return (long)(rate / 8.0 * secs);
        }
        catch (Exception e) when (e is not OperationCanceledException) { return 0; }
    }

    [GeneratedRegex(@"#EXTINF:([0-9.]+)")]
    private static partial Regex ExtInfRx();

    readonly record struct HlsVariantAttrs(long Bandwidth, long AverageBandwidth, int Width, int Height, double Fps, string? AudioGroup);

    static HlsVariantAttrs ReadVariantAttrs(Dictionary<string, string> a)
    {
        long bw = a.TryGetValue("BANDWIDTH", out var b) && long.TryParse(b, out var n) ? n : 0;
        long avg = (a.TryGetValue("AVERAGE-BANDWIDTH", out var ab) || a.TryGetValue("AVERAGE_BANDWIDTH", out ab)) && long.TryParse(ab, out var an) ? an : 0;
        int w = 0, h = 0;
        if (a.TryGetValue("RESOLUTION", out var res) && res.Split('x') is { Length: 2 } xy) { int.TryParse(xy[0], out w); int.TryParse(xy[1], out h); }
        double fps = a.TryGetValue("FRAME-RATE", out var f) && double.TryParse(f, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0;
        return new(bw, avg, w, h, fps, a.GetValueOrDefault("AUDIO"));
    }

    internal static string Text(byte[] b) => System.Text.Encoding.UTF8.GetString(b);
}
