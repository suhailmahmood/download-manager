using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// A local HTTP server that throttles each TCP connection, like many CDNs do. Each test group gets its own
/// (<see cref="TestContext.ServerAsync"/>), so the counters and switches below belong to that group alone.
/// </summary>
sealed class TestServer : IAsyncDisposable
{
    /// <summary>Bytes/s per connection unless the request's <c>?rate=</c> says otherwise (0: unthrottled).</summary>
    public const int PerConnRate = 4 * 1024 * 1024;
    const int Chunk = 64 * 1024;
    public static readonly DateTimeOffset LastModified = new(2023, 5, 17, 10, 30, 0, TimeSpan.Zero);

    // counters, read by the tests
    /// <summary>Bytes sent by /file and its kin, per TCP connection id.</summary>
    public readonly ConcurrentDictionary<string, long> Conns = new();
    public long Served;
    public int MaxInflight, ConcLive, ConcPeak, AlwaysDropHits, StallHits, SilentHits;
    /// <summary>Requests /auth/ranged turned away for lacking the credentials, and requests /capped refused for being one too many.</summary>
    public int AuthRefused, CappedRefused;
    /// <summary>Milliseconds /hls-big took to send its segment.</summary>
    public long BigSendMs;
    /// <summary>Requests per resumable HLS/DASH segment: "plain/s3.ts", "dash/v-003.m4s".</summary>
    public readonly ConcurrentDictionary<string, int> RhlsHits = new();
    /// <summary>Requests per /forbidden-first link (its <c>?key=</c>), refused or served.</summary>
    public readonly ConcurrentDictionary<string, int> ForbiddenHits = new();

    // switches, set by the tests
    /// <summary>Version of the /file content (its bytes and ETag).</summary>
    public int Ver = 1;
    /// <summary>1: /file answers with a web page, like an expired link.</summary>
    public int HtmlMode;
    /// <summary>Set once a <c>?flip=1</c> request has switched <see cref="Ver"/> to 2.</summary>
    public int Flipped;
    /// <summary>Bytes sent by <c>?flip=1</c> requests since <see cref="ArmFlip"/>: the flip comes when they pass 30% of the file.</summary>
    long _flipServed;
    /// <summary>Delay in ms before each resumable HLS/DASH media segment.</summary>
    public volatile int RhlsDelay;
    /// <summary>The media playlist /rhls/master.m3u8 points at.</summary>
    public volatile string RhlsVariant = "plain";

    int _inflight, _norangeDropHits, _cappedInflight, _swapHits, _swapVer = 1;
    readonly byte[] _hlsKey = RandomNumberGenerator.GetBytes(16);
    readonly ConcurrentDictionary<string, DateTime> _liveStarts = new();
    readonly WebApplication _app;

    public string Url { get; private set; } = "";

    TestServer()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => o.Listen(System.Net.IPAddress.Loopback, 0));
        _app = builder.Build();
        MapFiles(_app);
        MapFailures(_app);
        MapHls(_app);
        MapDash(_app);
    }

    public static async Task<TestServer> StartAsync()
    {
        var s = new TestServer();
        await s._app.StartAsync();
        s.Url = s._app.Urls.First().Replace("[::1]", "127.0.0.1");
        return s;
    }

    /// <summary>Serves version 1 of /file again and lets the next <c>?flip=1</c> download switch it to 2 once 30% of it has been sent.</summary>
    public void ArmFlip() { Interlocked.Exchange(ref _flipServed, 0); Interlocked.Exchange(ref Flipped, 0); Interlocked.Exchange(ref Ver, 1); }

    public async ValueTask DisposeAsync() { await _app.StopAsync(); await _app.DisposeAsync(); }

    static long Q(HttpContext c, string k, long d) => long.TryParse(c.Request.Query[k], out var v) ? v : d;

    /// <summary>Range "bytes=from-to" of the request, clamped to <paramref name="size"/>; null when it asks for no range.</summary>
    static (long from, long to)? Range(HttpContext c, long size)
    {
        var rh = c.Request.Headers.Range.ToString();
        if (!rh.StartsWith("bytes=")) return null;
        var p = rh[6..].Split('-');
        long from = long.Parse(p[0]);
        long to = p[1].Length > 0 ? Math.Min(long.Parse(p[1]), size - 1) : size - 1;
        return (from, to);
    }

    /// <summary>Sends bytes <paramref name="from"/>..<paramref name="to"/> of version <paramref name="myVer"/> at the connection's rate; <paramref name="abortAt"/> (or <c>?abortKB=</c>) kills the connection after that many bytes.</summary>
    async Task Send(HttpContext c, long size, long from, long to, bool ranged, int myVer, long abortAt = 0)
    {
        c.Response.StatusCode = ranged ? 206 : 200;
        if (ranged) c.Response.Headers.ContentRange = $"bytes {from}-{to}/{size}";
        c.Response.ContentLength = to - from + 1;
        c.Response.ContentType = "application/octet-stream";
        Conns.AddOrUpdate(c.Connection.Id, 1, (_, v) => v + 1);
        long rate = Q(c, "rate", PerConnRate), abortAfter = abortAt > 0 ? abortAt : Q(c, "abortKB", 0) * 1024;
        long pos = from, sent = 0; var sw = Stopwatch.StartNew();
        while (pos <= to)
        {
            int n = (int)Math.Min(Chunk, to - pos + 1);
            await c.Response.Body.WriteAsync(Gen(pos, n, myVer), c.RequestAborted);
            Interlocked.Add(ref Served, n);
            pos += n; sent += n;
            if (Q(c, "flip", 0) == 1 && Interlocked.Add(ref _flipServed, n) > size * 0.3 && Interlocked.Exchange(ref Flipped, 1) == 0) Interlocked.Exchange(ref Ver, 2);
            if (abortAfter > 0 && sent >= abortAfter && pos <= to) { c.Abort(); return; } // connection dies mid-body
            if (rate > 0)
            {
                var due = TimeSpan.FromSeconds((double)sent / rate) - sw.Elapsed;
                if (due > TimeSpan.Zero) await Task.Delay(due, c.RequestAborted);
            }
        }
    }

    /// <summary>Answers a request for a file of <paramref name="size"/> bytes that honours Range.</summary>
    Task SendRanged(HttpContext c, long size, int ver = 1)
    {
        c.Response.Headers.AcceptRanges = "bytes";
        return Range(c, size) is { } r ? Send(c, size, r.from, r.to, true, ver) : Send(c, size, 0, size - 1, false, ver);
    }

    static long Mb(HttpContext c) => Q(c, "mb", DefaultMb) * 1024 * 1024;

    void MapFiles(WebApplication app)
    {
        // ?mb= size, ?rate= bytes/s per connection, ?abortKB= drop after, ?flip=1 replace the file at 30%, ?holdMs= late headers
        app.MapGet("/file", async c =>
        {
            if (Volatile.Read(ref HtmlMode) == 1) { c.Response.ContentType = "text/html"; await c.Response.WriteAsync("<html><body>link expired</body></html>"); return; }
            if (Q(c, "holdMs", 0) is > 0 and var hold) await Task.Delay((int)hold, c.RequestAborted); // a slow server: headers come late
            int myVer = Volatile.Read(ref Ver);
            long size = Mb(c) + (myVer == 2 && Q(c, "flip", 0) == 1 ? SwapGrowth : 0); // a file replaced mid-download has another size: a same-size one is taken for the same file
            c.Response.Headers.AcceptRanges = "bytes";
            var etag = $"\"v{myVer}\"";
            c.Response.Headers.ETag = etag;
            c.Response.Headers.LastModified = LastModified.ToString("R");
            var ifRange = c.Request.Headers.IfRange.ToString();
            if (Range(c, size) is { } r && (ifRange.Length == 0 || ifRange == etag)) // If-Range mismatch => full 200, like real servers
                await Send(c, size, r.from, r.to, true, myVer);
            else await Send(c, size, 0, size - 1, false, myVer);
        });
        app.MapMethods("/head-size", new[] { "HEAD" }, c => { c.Response.ContentLength = 6_700_000; return Task.CompletedTask; }); // the real size behind a format's estimate
        app.MapGet("/norange", async c => await Send(c, Mb(c), 0, Mb(c) - 1, false, 1)); // ignores Range
        // /conc: how many requests the server has open right now (ConcLive), and the most since the last reset (ConcPeak)
        app.MapGet("/conc", async c =>
        {
            int now = Interlocked.Increment(ref ConcLive);
            int prev; while ((prev = Volatile.Read(ref ConcPeak)) < now && Interlocked.CompareExchange(ref ConcPeak, now, prev) != prev) { }
            try { await SendRanged(c, Mb(c)); }
            finally { Interlocked.Decrement(ref ConcLive); }
        });
        app.MapGet("/auth/file", async c =>
        {
            if (!Authorized(c)) return;
            long size = 2 * 1024 * 1024;
            await Send(c, size, 0, size - 1, false, 1);
        });
        // the same credentials, for a file that honours Range: every connection of a segmented download must carry them
        app.MapGet("/auth/ranged", async c =>
        {
            if (!Authorized(c)) { Interlocked.Increment(ref AuthRefused); return; }
            await SendRanged(c, Mb(c));
        });
        app.MapGet("/media/{**path}", (HttpContext c, string path) =>
        {
            var f = Path.Combine(Media.Dir, path.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(f)) return Results.NotFound();
            var ct = f.EndsWith(".mpd") ? "application/dash+xml" : "application/octet-stream";
            return Results.File(f, ct, enableRangeProcessing: true);
        });
    }

    /// <summary>True when the request carries Basic user:p@ss; otherwise answers 401 and returns false.</summary>
    static bool Authorized(HttpContext c)
    {
        if (c.Request.Headers.Authorization == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:p@ss"))) return true;
        c.Response.StatusCode = 401; c.Response.Headers.WWWAuthenticate = "Basic realm=\"t\"";
        return false;
    }

    public const long SwapGrowth = 4096;

    void MapFailures(WebApplication app)
    {
        const long Four = 4L * 1024 * 1024;
        // first request dies mid-body, later ones are complete; Range is always ignored
        app.MapGet("/norange-drop", async c => await Send(c, Four, 0, Four - 1, false, 1, Interlocked.Increment(ref _norangeDropHits) == 1 ? 700_000 : 0));
        // every request dies at the same byte
        app.MapGet("/norange-always-drop", async c => { Interlocked.Increment(ref AlwaysDropHits); await Send(c, Four, 0, Four - 1, false, 1, 700_000); });
        app.MapGet("/limited", async c => // allows 4 simultaneous requests, answers 429 beyond that
        {
            int now = Interlocked.Increment(ref _inflight);
            int prev; while ((prev = Volatile.Read(ref MaxInflight)) < now && Interlocked.CompareExchange(ref MaxInflight, now, prev) != prev) { }
            try
            {
                if (now > 4) { c.Response.StatusCode = 429; c.Response.Headers.RetryAfter = "1"; return; }
                await SendRanged(c, Mb(c));
            }
            finally { Interlocked.Decrement(ref _inflight); }
        });
        app.MapGet("/capped", async c => // allows 2 simultaneous requests, answers 403 beyond that (a per-client connection cap)
        {
            int now = Interlocked.Increment(ref _cappedInflight);
            try
            {
                if (now > 2) { Interlocked.Increment(ref CappedRefused); c.Response.StatusCode = 403; return; }
                await SendRanged(c, Mb(c));
            }
            finally { Interlocked.Decrement(ref _cappedInflight); }
        });
        // ?key= names the link, ?refuse= how many of its first requests get 403 (a CDN link refused for its first seconds)
        app.MapGet("/forbidden-first", async c =>
        {
            if (ForbiddenHits.AddOrUpdate(c.Request.Query["key"].ToString(), 1, (_, v) => v + 1) <= Q(c, "refuse", 0)) { c.Response.StatusCode = 403; return; }
            await SendRanged(c, Mb(c));
        });
        // /swap0: 4 MB with ETag "s1". The first ranged request (the probe) gets 64 KB, then, once the other connections had time
        // to take their ranges, the file is replaced (ETag "s2") and that connection dies: its retry at byte 0 asks with If-Range "s1"
        app.MapGet("/swap0", async c =>
        {
            bool first = Interlocked.Increment(ref _swapHits) == 1;
            int ver = Volatile.Read(ref _swapVer);
            var etag = $"\"s{ver}\"";
            c.Response.Headers.AcceptRanges = "bytes";
            c.Response.Headers.ETag = etag;
            var r = Range(c, Four);
            if (first && r != null)
            {
                c.Response.StatusCode = 206;
                c.Response.Headers.ContentRange = $"bytes 0-{Four - 1}/{Four}";
                c.Response.ContentLength = Four;
                await c.Response.Body.WriteAsync(Gen(0, Chunk, ver));
                await c.Response.Body.FlushAsync();
                await Task.Delay(1000);
                Volatile.Write(ref _swapVer, 2);
                c.Abort();
                return;
            }
            var ifRange = c.Request.Headers.IfRange.ToString();
            long size = ver == 1 ? Four : Four + SwapGrowth; // the replacement has another size: a same-size file is taken for the same file
            if (Range(c, size) is { } rr && (ifRange.Length == 0 || ifRange == etag)) await Send(c, size, rr.from, rr.to, true, ver);
            else await Send(c, size, 0, size - 1, false, ver);
        });
        // /etag-edges: one file, but a request for a range starting at 0 carries another ETag than the other ranges (CDN edge vs origin)
        app.MapGet("/etag-edges", async c =>
        {
            long size = Mb(c);
            if (Q(c, "holdMs", 0) is > 0 and var hold) await Task.Delay((int)hold, c.RequestAborted); // all connections have sent their request before any answer
            c.Response.Headers.AcceptRanges = "bytes";
            var r = Range(c, size);
            var etag = r is { from: 0 } ? "\"edge\"" : "\"origin\"";
            c.Response.Headers.ETag = etag;
            var ifRange = c.Request.Headers.IfRange.ToString();
            if (r is { } rr && (ifRange.Length == 0 || ifRange == etag)) await Send(c, size, rr.from, rr.to, true, 1);
            else await Send(c, size, 0, size - 1, false, 1);
        });
        app.MapGet("/busy", c => { c.Response.StatusCode = 503; return Task.CompletedTask; }); // a server having a bad moment
        // /stall: the first request gets 1 MB and then silence without the connection closing
        app.MapGet("/stall", async c =>
        {
            c.Response.Headers.AcceptRanges = "bytes";
            var r = Range(c, Four); var (from, to) = r ?? (0, Four - 1); bool ranged = r != null;
            c.Response.StatusCode = ranged ? 206 : 200;
            if (ranged) c.Response.Headers.ContentRange = $"bytes {from}-{to}/{Four}";
            c.Response.ContentLength = to - from + 1;
            if (Interlocked.Increment(ref StallHits) == 1)
            {
                await c.Response.Body.WriteAsync(Gen(from, 1 << 20, 1));
                await c.Response.Body.FlushAsync();
                try { await Task.Delay(Timeout.Infinite, c.RequestAborted); } catch (OperationCanceledException) { }
                return;
            }
            for (long pos = from; pos <= to; pos += Chunk) await c.Response.Body.WriteAsync(Gen(pos, (int)Math.Min(Chunk, to - pos + 1), 1), c.RequestAborted);
        });
        // /silent-headers: the second request (the first one after the probe) never gets its response headers
        app.MapGet("/silent-headers", async c =>
        {
            if (Interlocked.Increment(ref SilentHits) == 2) { try { await Task.Delay(Timeout.Infinite, c.RequestAborted); } catch (OperationCanceledException) { } return; }
            c.Response.Headers.AcceptRanges = "bytes";
            var r = Range(c, Four); var (from, to) = r ?? (0, Four - 1); bool ranged = r != null;
            c.Response.StatusCode = ranged ? 206 : 200;
            if (ranged) c.Response.Headers.ContentRange = $"bytes {from}-{to}/{Four}";
            c.Response.ContentLength = to - from + 1;
            for (long pos = from; pos <= to; pos += Chunk) await c.Response.Body.WriteAsync(Gen(pos, (int)Math.Min(Chunk, to - pos + 1), 1), c.RequestAborted);
        });
    }

    static Task Playlist(HttpContext c, StringBuilder sb) { c.Response.ContentType = "application/vnd.apple.mpegurl"; return c.Response.WriteAsync(sb.ToString()); }

    byte[] Encrypt(byte[] plain, int seq)
    {
        var iv = new byte[16]; BitConverter.GetBytes((ulong)seq).Reverse().ToArray().CopyTo(iv, 8);
        using var aes = Aes.Create(); aes.Key = _hlsKey;
        return aes.EncryptCbc(plain, iv, PaddingMode.PKCS7);
    }

    void MapHls(WebApplication app)
    {
        // /hls: 12 AES-128 segments
        app.MapGet("/hls/index.m3u8", c =>
        {
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n");
            sb.Append("#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\"\n");
            for (int i = 0; i < 12; i++) sb.Append($"#EXTINF:4.0,\nseg{i}.ts\n");
            sb.Append("#EXT-X-ENDLIST\n");
            return Playlist(c, sb);
        });
        app.MapGet("/hls/key.bin", c => c.Response.Body.WriteAsync(_hlsKey).AsTask());
        app.MapGet("/hls/{name}", async c =>
        {
            int i = int.Parse(((string)c.Request.RouteValues["name"]!).Replace("seg", "").Replace(".ts", ""));
            c.Response.ContentType = "video/mp2t";
            await c.Response.Body.WriteAsync(Encrypt(HlsPlain(i), i));
        });

        // live HLS: one new 1-second segment per second; ends after 6 segments unless ?endless=1
        app.MapGet("/live/index.m3u8", c =>
        {
            var start = _liveStarts.GetOrAdd(c.Request.Query["id"].ToString(), _ => DateTime.UtcNow);
            int have = 1 + (int)(DateTime.UtcNow - start).TotalSeconds;
            bool endless = c.Request.Query["endless"] == "1";
            if (!endless) have = Math.Min(have, 6);
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n");
            for (int i = 0; i < have; i++) sb.Append($"#EXTINF:1.0,\nseg{i}.ts\n");
            if (!endless && have >= 6) sb.Append("#EXT-X-ENDLIST\n");
            return Playlist(c, sb);
        });
        app.MapGet("/live/{name}", async c =>
        {
            int i = int.Parse(((string)c.Request.RouteValues["name"]!).Replace("seg", "").Replace(".ts", ""));
            await c.Response.Body.WriteAsync(HlsPlain(i));
        });

        // /hls-big: one 32 MB segment, its bytes those of /file (more than the loopback socket buffers take ahead of the reader)
        app.MapGet("/hls-big/index.m3u8", c => Playlist(c, new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:10\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:10.0,\nbig.ts\n#EXT-X-ENDLIST\n")));
        app.MapGet("/hls-big/big.ts", async c =>
        {
            const int Len = 32 << 20;
            c.Response.ContentType = "video/mp2t";
            c.Response.ContentLength = Len;
            var sw = Stopwatch.StartNew();
            for (int pos = 0; pos < Len; pos += Chunk) await c.Response.Body.WriteAsync(Gen(pos, Math.Min(Chunk, Len - pos), 1), c.RequestAborted);
            Interlocked.Exchange(ref BigSendMs, sw.ElapsedMilliseconds);
        });

        // live HLS that lists 5 segments at once and never ends: segment 0 comes at once, the others take 10 s each
        app.MapGet("/live-slow/index.m3u8", c =>
        {
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:2\n#EXT-X-MEDIA-SEQUENCE:0\n");
            for (int i = 0; i < 5; i++) sb.Append($"#EXTINF:1.0,\nseg{i}.ts\n");
            return Playlist(c, sb);
        });
        app.MapGet("/live-slow/{name}", async (HttpContext c, string name) =>
        {
            int i = int.Parse(name[3..^3]);
            if (i > 0) try { await Task.Delay(10_000, c.RequestAborted); } catch (OperationCanceledException) { return; }
            await c.Response.Body.WriteAsync(HlsPlain(i));
        });

        // resumable HLS: /rhls/{v}/index.m3u8 has 20 segments (each delayed by RhlsDelay) for v = plain | enc (AES-128) | other (different content);
        // /rhls/master.m3u8 points at RhlsVariant
        app.MapGet("/rhls/master.m3u8", c => c.Response.WriteAsync($"#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000\n{RhlsVariant}/index.m3u8\n"));
        app.MapGet("/rhls/{v}/index.m3u8", (HttpContext c, string v) =>
        {
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n");
            if (v == "enc") sb.Append("#EXT-X-KEY:METHOD=AES-128,URI=\"/hls/key.bin\"\n");
            for (int i = 0; i < 20; i++) sb.Append($"#EXTINF:4.0,\ns{i}.ts\n");
            sb.Append("#EXT-X-ENDLIST\n");
            return c.Response.WriteAsync(sb.ToString());
        });
        app.MapGet("/rhls/{v}/{name}", async (HttpContext c, string v, string name) =>
        {
            RhlsHits.AddOrUpdate($"{v}/{name}", 1, (_, x) => x + 1);
            await Task.Delay(RhlsDelay);
            int i = int.Parse(name[1..^3]);
            var plain = RhlsPlain(v, i);
            await c.Response.Body.WriteAsync(v == "enc" ? Encrypt(plain, i) : plain);
        });

        // /hls404: segment 5 is missing, the others are slow, so the failure lands while earlier segments are still being fetched
        app.MapGet("/hls404/index.m3u8", c =>
        {
            var sb = new StringBuilder("#EXTM3U\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n");
            for (int i = 0; i < 8; i++) sb.Append($"#EXTINF:4.0,\ns{i}.ts\n");
            sb.Append("#EXT-X-ENDLIST\n");
            return Playlist(c, sb);
        });
        app.MapGet("/hls404/{name}", async (HttpContext c, string name) =>
        {
            int i = int.Parse(name[1..^3]);
            if (i == 5) { c.Response.StatusCode = 404; return; }
            try { await Task.Delay(1000, c.RequestAborted); } catch (OperationCanceledException) { return; }
            await c.Response.Body.WriteAsync(HlsPlain(i));
        });
    }

    const string RdashVideo = """<AdaptationSet contentType="video"><Representation id="v" bandwidth="1000"><SegmentTemplate timescale="1" duration="1" startNumber="0" initialization="/rdash/init-$RepresentationID$.mp4" media="/rdash/$RepresentationID$-$Number%03d$.m4s"/></Representation></AdaptationSet>""";
    static string Rmpd(string audioMedia) => $"""<?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT20S"><Period>{RdashVideo}<AdaptationSet contentType="audio"><Representation id="a" bandwidth="100"><SegmentTemplate timescale="1" duration="1" startNumber="0" initialization="/rdash/init-$RepresentationID$.mp4" media="{audioMedia}"/></Representation></AdaptationSet></Period></MPD>""";

    static Task Mpd(HttpContext c, string xml) { c.Response.ContentType = "application/dash+xml"; return c.Response.WriteAsync(xml); }

    void MapDash(WebApplication app)
    {
        app.MapGet("/drm.mpd", c => Mpd(c, """<?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT10S"><Period><AdaptationSet contentType="video"><ContentProtection schemeIdUri="urn:uuid:edef8ba9-79d6-4ace-a3c8-27dcd51d21ed"/><Representation id="v" bandwidth="1000"><BaseURL>x.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>"""));
        // single-file DASH track whose file is missing
        app.MapGet("/single404.mpd", c => Mpd(c, """<?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT10S"><Period><AdaptationSet contentType="video"><Representation id="v" bandwidth="1000"><BaseURL>missing.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>"""));
        app.MapGet("/dynamic.mpd", c => Mpd(c, """<?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="dynamic"><Period><AdaptationSet contentType="video"><Representation id="v" bandwidth="1000"><BaseURL>x.mp4</BaseURL></Representation></AdaptationSet></Period></MPD>"""));

        // resumable DASH: /rdash/m.mpd has a video and an audio SegmentTemplate track of 20 segments each (media segments delayed by RhlsDelay);
        // /rdash-bad/m.mpd has the same video and an audio track that is missing
        app.MapGet("/rdash/m.mpd", c => c.Response.WriteAsync(Rmpd("/rdash/$RepresentationID$-$Number%03d$.m4s")));
        app.MapGet("/rdash-bad/m.mpd", c => c.Response.WriteAsync(Rmpd("/rdash-missing/$Number$.m4s")));
        app.MapGet("/rdash/{name}", async (HttpContext c, string name) =>
        {
            RhlsHits.AddOrUpdate("dash/" + name, 1, (_, x) => x + 1);
            if (!name.StartsWith("init")) await Task.Delay(RhlsDelay);
            await c.Response.Body.WriteAsync(RdashPlain(name));
        });
    }
}
