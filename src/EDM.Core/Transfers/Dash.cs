using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace EDM.Transfers;

sealed class DashTrack
{
    public string Kind = "";           // "video" | "audio"
    public string Id = "";
    public Uri? SingleFile;            // BaseURL-only / SegmentBase representation: one plain file
    public MediaSegment? Init;
    public List<MediaSegment> Segments = new();
}

/// <summary>
/// MPEG-DASH (static manifests of one period): picks the best video and audio representation, downloads their segments with the
/// same ordered parallel pipeline HLS uses (both tracks at once, each resumable from its checkpoint), and merges
/// the two tracks with ffmpeg. Streams that declare ContentProtection are refused: EDM downloads what the server
/// hands out, it does not decrypt DRM.
/// </summary>
static partial class Dash
{
    /// <summary>The probe's content type or address says DASH manifest (<see cref="LooksLikeMpd"/> checks the body).</summary>
    public static bool IsManifest(ProbeResult p) =>
        p.ContentType is { } ct && ct.Contains("dash+xml", StringComparison.OrdinalIgnoreCase)
        || p.FinalUri.AbsolutePath.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);

    public static bool LooksLikeMpd(string text) => text.Contains("<MPD", StringComparison.Ordinal);

    static IEnumerable<XElement> Kids(XElement e, string name) => e.Elements().Where(x => x.Name.LocalName == name);
    static XElement? Kid(XElement e, string name) => Kids(e, name).FirstOrDefault();
    static string? A(XElement e, string name) => (string?)e.Attribute(name);

    static Uri Resolve(Uri b, XElement? e)
    {
        var s = e == null ? null : Kid(e, "BaseURL")?.Value.Trim();
        return string.IsNullOrEmpty(s) ? b : new Uri(b, s);
    }

    [GeneratedRegex(@"\$(\w*)(?:%0(\d+)d)?\$")]
    private static partial Regex TemplateRx();

    static string Expand(string t, string repId, long bw, long number, long time) =>
        TemplateRx().Replace(t, m =>
        {
            string fmt(long v) => m.Groups[2].Success ? v.ToString("D" + m.Groups[2].Value, CultureInfo.InvariantCulture) : v.ToString(CultureInfo.InvariantCulture);
            return m.Groups[1].Value switch
            {
                "" => "$",
                "RepresentationID" => repId,
                "Number" => fmt(number),
                "Bandwidth" => fmt(bw),
                "Time" => fmt(time),
                _ => m.Value,
            };
        });

    static (long off, long len)? Range(string? r)
    {
        if (string.IsNullOrEmpty(r)) return null;
        var p = r.Split('-');
        if (p.Length != 2 || !long.TryParse(p[0], out var a) || !long.TryParse(p[1], out var b)) return null;
        return (a, b - a + 1);
    }

    static string Kind(XElement set, XElement rep)
    {
        var ct = A(set, "contentType") ?? A(rep, "contentType");
        var mime = A(rep, "mimeType") ?? A(set, "mimeType") ?? "";
        if (string.IsNullOrEmpty(ct)) ct = mime.Split('/')[0];
        return ct;
    }

    public static List<DashTrack> Parse(string xml, Uri mpdUrl)
    {
        var root = XDocument.Parse(xml).Root ?? throw new InvalidDataException("empty MPD");
        if (A(root, "type") == "dynamic") throw new NotSupportedException("live DASH (type=dynamic) is not supported");
        var mpdBase = Resolve(mpdUrl, root);
        var periods = Kids(root, "Period").ToList();
        if (periods.Count == 0) throw new InvalidDataException("MPD has no Period");
        // each period is a stretch of the presentation with its own tracks; downloading only the first would cut the video short
        if (periods.Count > 1) throw new NotSupportedException($"DASH manifests with several periods ({periods.Count}) are not supported");
        var period = periods[0];
        var periodBase = Resolve(mpdBase, period);
        double totalSec = 0;
        var dur = A(period, "duration") ?? A(root, "mediaPresentationDuration");
        if (dur != null) totalSec = XmlConvert.ToTimeSpan(dur).TotalSeconds;

        var best = new Dictionary<string, (XElement set, XElement rep, long bw)>();
        foreach (var set in Kids(period, "AdaptationSet"))
            foreach (var rep in Kids(set, "Representation"))
            {
                var kind = Kind(set, rep);
                if (kind is not ("video" or "audio")) continue;
                if (Kid(set, "ContentProtection") != null || Kid(rep, "ContentProtection") != null)
                    throw new NotSupportedException("this stream is DRM-protected (ContentProtection in the manifest); EDM does not decrypt DRM");
                long bw = long.TryParse(A(rep, "bandwidth"), out var b) ? b : 0;
                if (!best.TryGetValue(kind, out var cur) || bw > cur.bw) best[kind] = (set, rep, bw);
            }
        if (best.Count == 0) throw new InvalidDataException("MPD has no audio or video representations");

        var tracks = new List<DashTrack>();
        foreach (var kind in new[] { "video", "audio" })
        {
            if (!best.TryGetValue(kind, out var x)) continue;
            var (set, rep, bw) = x;
            var id = A(rep, "id") ?? "";
            var baseUri = Resolve(Resolve(periodBase, set), rep);
            var t = new DashTrack { Kind = kind, Id = id };

            var tmpl = Kid(rep, "SegmentTemplate") ?? Kid(set, "SegmentTemplate");
            var list = Kid(rep, "SegmentList") ?? Kid(set, "SegmentList");
            if (tmpl != null)
            {
                long timescale = long.TryParse(A(tmpl, "timescale"), out var ts) && ts > 0 ? ts : 1;
                long startNumber = long.TryParse(A(tmpl, "startNumber"), out var sn) ? sn : 1;
                var init = A(tmpl, "initialization");
                if (init != null) t.Init = new MediaSegment { Url = new Uri(baseUri, Expand(init, id, bw, 0, 0)), Seq = -1 };
                var media = A(tmpl, "media") ?? throw new InvalidDataException("SegmentTemplate without media");
                var timeline = Kid(tmpl, "SegmentTimeline");
                long num = startNumber;
                if (timeline != null)
                {
                    long time = 0; bool first = true;
                    foreach (var s in Kids(timeline, "S"))
                    {
                        if (long.TryParse(A(s, "t"), out var st)) time = st; else if (first) time = 0;
                        first = false;
                        long d = long.Parse(A(s, "d")!, CultureInfo.InvariantCulture);
                        long r = long.TryParse(A(s, "r"), out var rr) ? rr : 0;
                        if (r < 0) r = totalSec > 0 ? (long)Math.Ceiling((totalSec * timescale - time) / d) - 1 : 0;
                        for (long k = 0; k <= r; k++, time += d, num++)
                            t.Segments.Add(new MediaSegment { Url = new Uri(baseUri, Expand(media, id, bw, num, time)), Seq = num });
                    }
                }
                else
                {
                    long d = long.Parse(A(tmpl, "duration") ?? throw new InvalidDataException("SegmentTemplate without duration or timeline"), CultureInfo.InvariantCulture);
                    if (totalSec <= 0) throw new InvalidDataException("MPD has no duration");
                    long count = (long)Math.Ceiling(totalSec * timescale / d);
                    for (long k = 0; k < count; k++, num++)
                        t.Segments.Add(new MediaSegment { Url = new Uri(baseUri, Expand(media, id, bw, num, k * d)), Seq = num });
                }
            }
            else if (list != null)
            {
                var init = Kid(list, "Initialization");
                if (init != null)
                {
                    var rg = Range(A(init, "range"));
                    t.Init = new MediaSegment { Url = new Uri(baseUri, A(init, "sourceURL") ?? ""), Offset = rg?.off, Length = rg?.len, Seq = -1 };
                }
                long n = 0;
                foreach (var su in Kids(list, "SegmentURL"))
                {
                    var rg = Range(A(su, "mediaRange"));
                    t.Segments.Add(new MediaSegment { Url = new Uri(baseUri, A(su, "media") ?? ""), Offset = rg?.off, Length = rg?.len, Seq = n++ });
                }
            }
            else if (Kid(rep, "BaseURL") != null || Kid(set, "BaseURL") != null || Kid(period, "BaseURL") != null || Kid(root, "BaseURL") != null)
                t.SingleFile = baseUri; // one progressive file (SegmentBase / plain BaseURL)
            else throw new InvalidDataException($"cannot find segments for representation '{id}'");

            if (t.SingleFile == null && t.Segments.Count == 0) throw new InvalidDataException($"representation '{id}' has no segments");
            tracks.Add(t);
        }
        return tracks;
    }

    public static async Task RunAsync(IJobRun run, string text, Uri baseUri)
    {
        var rq = run.Request; var cfg = run.Config; var ct = run.Token;
        var tracks = Parse(text, baseUri);
        var ws = DownloadWorkspace.ForStream(run, ".mp4", ".mpd");
        static Track TrackOf(DashTrack t) => t.Kind == "video" ? Track.Video : Track.Audio;
        run.BeginDownloading(tracks.Select(TrackOf).ToArray());
        int n = Http.ConnectionsFor(cfg, rq, baseUri.Host);
        var keys = new SegmentTracks.KeyCache();
        var parts = tracks.Select(t => ws.TrackFile(TrackOf(t))).ToList();

        Task Fetch(DashTrack t, CancellationToken c)
        {
            var track = TrackOf(t);
            var part = ws.TrackFile(track);
            if (t.SingleFile == null)
                return SegmentTracks.TrackAsync(run, ws, new SegmentTrack(track, part, $"{baseUri}#{t.Kind}:{t.Id}", t.Init, t.Segments), n, keys, c);
            if (File.Exists(part)) // finished by an earlier run
            {
                long len = new FileInfo(part).Length;
                run.Report(track, len);
                run.SetTotal(track, len);
                return Task.CompletedTask;
            }
            return Pair.FetchFileAsync(new TokenRun(run, c), t.SingleFile.ToString(), track);
        }

        try
        {
            await SegmentTracks.RunTracksAsync(ct, tracks.Select(t => (Func<CancellationToken, Task>)(c => Fetch(t, c))).ToArray()).ConfigureAwait(false);
        }
        catch
        {
            // the track files and checkpoints stay for the next run; so does a single-file track's work folder unless it is empty
            foreach (var t in tracks) try { Directory.Delete(ws.TrackWork(TrackOf(t))); } catch { }
            throw;
        }
        run.BeginFinishing();
        await ws.FinishTracksAsync(cfg, parts, ct).ConfigureAwait(false);
        ws.DeleteTemp();
    }
}
