/// <summary>HLS and DASH: playlists, live streams, encryption, resumable segment downloads and refused manifests.</summary>
static class StreamTests
{
    [Group("hls: AES-128, refused manifests, DASH work folder")]
    static async Task AesAndRefused(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // HLS with AES-128
        {
            var dir = test.Dir("hls");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/hls/index.m3u8", OutputDir = dir, Connections = 4, FileName = "v.ts" }, test.Cfg(dir));
            await job.RunAsync();
            var expected = Enumerable.Range(0, 12).SelectMany(HlsPlain).ToArray();
            var ok = job.State == JobState.Completed && File.Exists(Path.Combine(dir, "v.ts")) && File.ReadAllBytes(Path.Combine(dir, "v.ts")).AsSpan().SequenceEqual(expected);
            test.Check("HLS AES-128 12 segments in order, byte-exact", ok, job.Error ?? "");
        }

        // manifests we refuse, with a clear reason
        {
            var dir = test.Dir("refuse");
            var d1 = new DownloadJob(new DownloadRequest { Url = baseUrl + "/drm.mpd", OutputDir = dir }, test.Cfg(dir)); await d1.RunAsync();
            test.Check("DASH with ContentProtection is refused with a clear message", d1.State == JobState.Failed && (d1.Error ?? "").Contains("DRM"), d1.Error ?? "");
            var d2 = new DownloadJob(new DownloadRequest { Url = baseUrl + "/dynamic.mpd", OutputDir = dir }, test.Cfg(dir)); await d2.RunAsync();
            test.Check("live DASH (type=dynamic) is refused with a clear message", d2.State == JobState.Failed && (d2.Error ?? "").Contains("live DASH"), d2.Error ?? "");
        }

        // DASH single-file track that fails: no orphan "<part>.dl" work folder is left behind
        {
            var dir = test.Dir("dash-orphan");
            var j = new DownloadJob(new DownloadRequest { Url = baseUrl + "/single404.mpd", OutputDir = dir }, test.Cfg(dir)); await j.RunAsync();
            test.Check("DASH failed single-file track leaves no work folder", j.State == JobState.Failed && Directory.GetDirectories(dir).Length == 0,
                $"{j.State} {string.Join(",", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName))}");
        }
    }

    [Group("hls: live playlist polled until ENDLIST", Tier.Slow)]
    static async Task LiveEnds(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // live HLS ends by itself
        {
            var dir = test.Dir("live");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/live/index.m3u8?id=a", OutputDir = dir, Connections = 2, FileName = "live.ts" }, test.Cfg(dir));
            var sw = Stopwatch.StartNew();
            await job.RunAsync();
            var expected = Enumerable.Range(0, 6).SelectMany(HlsPlain).ToArray();
            var ok = job.State == JobState.Completed && File.Exists(Path.Combine(dir, "live.ts")) && File.ReadAllBytes(Path.Combine(dir, "live.ts")).AsSpan().SequenceEqual(expected);
            test.Check("live HLS: polls the playlist, appends new segments in order, stops at ENDLIST", ok && sw.Elapsed.TotalSeconds > 4, $"{sw.Elapsed.TotalSeconds:F1}s {job.Error}");
        }
    }

    [Group("hls: endless live recording stopped", Tier.Slow)]
    static async Task LiveEndless(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // live HLS that never ends: Stop keeps the recording
        {
            var dir = test.Dir("live2");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/live/index.m3u8?id=b&endless=1", OutputDir = dir, Connections = 2, FileName = "rec.ts" }, test.Cfg(dir));
            var run = job.Start();
            var sw = Stopwatch.StartNew();
            while (job.Downloaded < 3 * 300_000 && sw.Elapsed.TotalSeconds < 20) await Task.Delay(100);
            job.Stop(); await run;
            var f = Path.Combine(dir, "rec.ts");
            var got = File.Exists(f) ? File.ReadAllBytes(f) : Array.Empty<byte>();
            var prefix = Enumerable.Range(0, 40).SelectMany(HlsPlain).Take(got.Length).ToArray();
            test.Check("live HLS endless: stop finalizes the recording (Completed, content is a clean prefix)", job.State == JobState.Completed && got.Length >= 3 * 300_000 && got.AsSpan().SequenceEqual(prefix) && job.IsLive, $"state={job.State} bytes={got.Length} {job.Error}");
        }
    }

    [Group("hls: live recording stopped during its first batch")]
    static async Task LiveStoppedMidBatch(TestContext test)
    {
        var server = await test.ServerAsync();
        // the first poll lists 5 segments; segment 0 is written at once, the others take 10 s, so the stop lands inside the first batch
        var dir = test.Dir("live-mid");
        var job = new DownloadJob(new DownloadRequest { Url = server.Url + "/live-slow/index.m3u8", OutputDir = dir, Connections = 2, FileName = "rec.ts" }, test.Cfg(dir));
        var run = job.Start();
        await Until(() => job.Downloaded >= HlsPlain(0).Length || run.IsCompleted);
        job.Stop(); await run;
        var f = Path.Combine(dir, "rec.ts");
        var got = File.Exists(f) ? File.ReadAllBytes(f) : Array.Empty<byte>();
        test.Check("live HLS stopped inside its first batch: the segments already written are kept (Completed)",
            job.State == JobState.Completed && got.AsSpan().SequenceEqual(HlsPlain(0)), $"state={job.State} bytes={got.Length} {job.Error}");
    }

    [Group("hls: speed limit paces each segment's reads", Tier.Slow)]
    static async Task LimitPerRead(TestContext test)
    {
        var server = await test.ServerAsync();
        const long Len = 32L << 20;
        var (job, secs) = await test.Run(server.Url + "/hls-big/index.m3u8", 1, "hls-limit", lim: new SpeedLimiter { BytesPerSecond = 4 << 20 });
        long sendMs = Interlocked.Read(ref server.BigSendMs);
        test.Check("HLS limit 4 MB/s on one 32 MB segment: applied once (6-12 s), byte-exact", job.State == JobState.Completed && Verify(job.FilePath, Len) && secs is > 6 and < 12, $"{secs:F1}s {job.Error}");
        // the loopback socket buffers take a few MB ahead of the reader, so the server finishes somewhat before the client;
        // a segment fetched at full speed and paid for afterwards leaves the server in well under a second
        test.Check("HLS limit: the segment arrives at the limited rate, not in one full-speed burst", sendMs > secs * 1000 / 2, $"server sent it in {sendMs} ms of {secs:F1} s");
    }

    [Group("hls: playlist parsing")]
    static async Task Parsing(TestContext test)
    {
        // HLS EXT-X-KEY: only identity AES-128 with an http(s) URI and one METHOD is accepted
        {
            var bu = new Uri("http://h/p/x.m3u8");
            bool Refused(string tag) { try { Hls.Parse($"#EXTM3U\n{tag}\n#EXTINF:1,\ns.ts\n", bu); return false; } catch (NotSupportedException) { return true; } }
            bool okPlain = Hls.Parse("#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"k.bin\",KEYFORMAT=\"identity\"\n#EXTINF:1,\ns.ts\n", bu).Segments[0].Key?.Uri == "http://h/p/k.bin";
            test.Check("HLS key: KEYFORMAT, missing/duplicate METHOD and non-http URI are refused",
                okPlain && Refused("#EXT-X-KEY:METHOD=AES-128,URI=\"skd://k\",KEYFORMAT=\"com.apple.streamingkeydelivery\"")
                && Refused("#EXT-X-KEY:URI=\"k.bin\"") && Refused("#EXT-X-KEY:METHOD=SAMPLE-AES,METHOD=AES-128,URI=\"k.bin\"")
                && Refused("#EXT-X-KEY:METHOD=AES-128,URI=\"data:text/plain;base64,AAAA\""));
        }

        // HLS master with a separate audio rendition: the best variant's AUDIO group is found
        {
            var m = Hls.Parse("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"lo\",NAME=\"a\",URI=\"lo/a.m3u8\"\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"hi\",NAME=\"b\",DEFAULT=NO,URI=\"hi/b.m3u8\"\n"
                + "#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"hi\",NAME=\"c\",DEFAULT=YES,URI=\"hi/c.m3u8\"\n"
                + "#EXT-X-STREAM-INF:BANDWIDTH=1000,AUDIO=\"lo\"\nv1.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=5000,AUDIO=\"hi\"\nv5.m3u8\n", new Uri("http://h/p/m.m3u8"));
            var best = m.Select(0)!;
            test.Check("HLS master: default audio rendition of the chosen variant is picked", best.Url.ToString() == "http://h/p/v5.m3u8" && m.AudioFor(best)?.ToString() == "http://h/p/hi/c.m3u8", m.AudioFor(best)?.ToString() ?? "(none)");
        }

        // HLS master: a variant is chosen by picture height, with its own audio group
        {
            var m = Hls.Parse("#EXTM3U\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"lo\",NAME=\"a\",DEFAULT=YES,URI=\"lo.m3u8\"\n#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID=\"hi\",NAME=\"b\",DEFAULT=YES,URI=\"hi.m3u8\"\n"
                + "#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=640x360,AUDIO=\"lo\"\nv360.m3u8\n"
                + "#EXT-X-STREAM-INF:BANDWIDTH=2000000,RESOLUTION=1280x720,AUDIO=\"lo\"\nv720a.m3u8\n"
                + "#EXT-X-STREAM-INF:BANDWIDTH=2500000,RESOLUTION=1280x720,AUDIO=\"hi\"\nv720b.m3u8\n"
                + "#EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1920x1080,FRAME-RATE=60,AUDIO=\"hi\"\nv1080.m3u8\n", new Uri("http://h/p/m.m3u8"));
            var v360 = m.Select(360)!; var v720 = m.Select(720)!; var below = m.Select(144)!; var between = m.Select(900)!;
            test.Check("HLS master: Select picks the largest quality up to the one asked (highest bandwidth among equals), else the smallest above it",
                v360.Url.ToString() == "http://h/p/v360.m3u8" && v720.Url.ToString() == "http://h/p/v720b.m3u8" && below.Height == 360 && between.Url.ToString() == "http://h/p/v720b.m3u8" && m.Select(0)!.Fps == 60
                && m.AudioFor(v360)?.ToString() == "http://h/p/lo.m3u8" && m.AudioFor(v720)?.ToString() == "http://h/p/hi.m3u8");
        }

        // HLS master of a portrait video: a quality is the picture's short side, so 1080x1920 is 1080p
        {
            var m = Hls.Parse("#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000000,RESOLUTION=720x1280\nv720.m3u8\n"
                + "#EXT-X-STREAM-INF:BANDWIDTH=3000000,RESOLUTION=1080x1920\nv1080.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=6000000,RESOLUTION=1440x2560\nv1440.m3u8\n", new Uri("http://h/p/m.m3u8"));
            test.Check("HLS master: a portrait 1080x1920 variant counts as 1080p", m.Select(1080)!.Url.ToString() == "http://h/p/v1080.m3u8" && m.Select(720)!.Url.ToString() == "http://h/p/v720.m3u8",
                m.Select(1080)!.Url.ToString());
        }

        // DASH: a manifest of several periods is refused instead of being cut to its first period
        {
            const string Set = """<AdaptationSet contentType="video"><Representation id="v" bandwidth="1000"><BaseURL>x.mp4</BaseURL></Representation></AdaptationSet>""";
            string Mpd(int periods) => """<?xml version="1.0"?><MPD xmlns="urn:mpeg:dash:schema:mpd:2011" type="static" mediaPresentationDuration="PT10S">"""
                + string.Concat(Enumerable.Repeat("<Period>" + Set + "</Period>", periods)) + "</MPD>";
            var mu = new Uri("http://h/m.mpd");
            string? error = null;
            try { Dash.Parse(Mpd(2), mu); } catch (NotSupportedException e) { error = e.Message; }
            test.Check("DASH: a multi-period manifest is refused with a clear message; a single period parses", Dash.Parse(Mpd(1), mu).Count == 1 && error != null && error.Contains("period"), error ?? "(not refused)");
        }

        {
            var w = Hls.Parse("#EXTM3U\n#EXT-X-STREAM-INF:AVERAGE_BANDWIDTH=283989,BANDWIDTH=466312,RESOLUTION=400x224\nv.m3u8\n", new Uri("http://h/m.m3u8")).Variants[0];
            test.Check("HLS master: the average bit rate is read, also spelled with an underscore, and is not mistaken for the peak", w.AverageBandwidth == 283989 && w.Bandwidth == 466312);
        }
    }

    [Group("hls: strategy through the run context")]
    static async Task Context(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // HLS as a strategy on its own, through a run context that records every call
        {
            using var http = new HttpClient();
            var dir = test.Dir("ctx-hls");
            var fake = new RecordingRun(new DownloadRequest { Url = baseUrl + "/hls/index.m3u8", OutputDir = dir, Connections = 4, FileName = "v.ts" }, test.Cfg(dir));
            var text = await http.GetStringAsync(baseUrl + "/hls/index.m3u8");
            await Hls.RunAsync(fake, text, new Uri(baseUrl + "/hls/index.m3u8"));
            var calls = fake.Calls;
            int iDown = calls.IndexOf("BeginDownloading Video"), iFin = calls.IndexOf("BeginFinishing");
            test.Check("HLS context: enters Downloading once after the workspace is adopted, finishing once and last", iDown > calls.IndexOf("Adopt") && iFin == calls.Count - 1 && calls.Count(c => c.StartsWith("Begin")) == 2, string.Join(" | ", calls.Take(3)));
            var reports = fake.Received.ToArray();
            test.Check("HLS context: bytes reported per track never decrease and end at the stream length",
                reports.Zip(reports.Skip(1), (a, b) => b >= a).All(x => x) && reports.Length > 12 && reports[^1] == Enumerable.Range(0, 12).Sum(i => (long)HlsPlain(i).Length), $"{reports.Length} reports, last {reports.LastOrDefault()}");
            test.Check("HLS context: fraction is monotonic and below 1 until finishing", fake.Fractions.Count > 0 && fake.Fractions.Zip(fake.Fractions.Skip(1), (a, b) => b >= a).All(x => x) && fake.Fractions[^1] < 1);
            test.Check("HLS context: segment sizes are only estimates, so no file size is shown", fake.Totals.All(t => t.estimate) && fake.Totals.Count > 0);
            test.Check("HLS context: result is byte-exact", File.ReadAllBytes(Path.Combine(dir, "v.ts")).AsSpan().SequenceEqual(Enumerable.Range(0, 12).SelectMany(HlsPlain).ToArray()));
        }
    }

    [Group("hls: a missing segment fails the job")]
    static async Task MissingSegment(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        var dir = test.Dir("hls404");
        var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/hls404/index.m3u8", OutputDir = dir, Connections = 8 }, test.Cfg(dir));
        await job.RunAsync();
        test.Check("HLS: a missing segment fails the job with its own error, not the cancellation of the segments fetched beside it",
            job.State == JobState.Failed && (job.Error ?? "").Contains("404"), $"{job.State} {job.Error}");
    }

    // resumable HLS/DASH: pause keeps the segments written so far, resume continues from the checkpoint
    static int Hits(TestServer server, string prefix) => server.RhlsHits.Where(kv => kv.Key.StartsWith(prefix)).Sum(kv => kv.Value);
    static async Task PauseAt(DownloadJob job, long bytes)
    {
        var run = job.Start(); var sw = Stopwatch.StartNew();
        while (job.Downloaded < bytes && !run.IsCompleted && sw.Elapsed.TotalSeconds < 30) await Task.Delay(20);
        job.Stop(); await run;
    }
    /// <summary>Segments done according to a segment checkpoint file, -1 when there is none.</summary>
    static int Done(string checkpoint) => File.Exists(checkpoint) ? System.Text.Json.JsonDocument.Parse(File.ReadAllText(checkpoint)).RootElement.GetProperty("Done").GetInt32() : -1;

    [Group("hls: pause and resume from the segment checkpoint")]
    static async Task ResumableHls(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        int Hits(string prefix) => StreamTests.Hits(server, prefix);
        async Task Resume(DownloadJob job) { await job.RunAsync(); }

        foreach (var v in new[] { "plain", "enc" })
        {
            var dir = test.Dir("rhls-" + v);
            var job = new DownloadJob(new DownloadRequest { Url = $"{baseUrl}/rhls/{v}/index.m3u8", OutputDir = dir, Connections = 2, FileName = "r.ts" }, test.Cfg(dir));
            server.RhlsDelay = 100;
            await PauseAt(job, 6 * 300_000);
            var cp = Path.Combine(dir, "r.ts.part.seg");
            int done = Done(cp);
            test.Check($"HLS {v} pause: part and checkpoint are kept, checkpoint has some segments", job.State == JobState.Paused && File.Exists(Path.Combine(dir, "r.ts.part")) && done is > 0 and < 20, $"state={job.State} done={done}");
            server.RhlsDelay = 0;
            int before = Hits(v + "/");
            await Resume(job);
            var expected = Enumerable.Range(0, 20).SelectMany(i => RhlsPlain(v, i)).ToArray();
            var f = Path.Combine(dir, "r.ts");
            test.Check($"HLS {v} resume: completes byte-exact", job.State == JobState.Completed && File.Exists(f) && File.ReadAllBytes(f).AsSpan().SequenceEqual(expected), job.Error ?? "");
            test.Check($"HLS {v} resume: fetches only the segments the checkpoint lacks", Hits(v + "/") - before == 20 - done, $"{Hits(v + "/") - before} fetched, {done} kept");
            test.Check($"HLS {v} resume: no temp files left behind", Directory.GetFileSystemEntries(dir).Length == 1, string.Join(",", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName)));
        }

        // the master now points at another media playlist: the checkpoint does not match, the download starts over
        {
            var dir = test.Dir("rhls-switch");
            server.RhlsVariant = "plain"; server.RhlsDelay = 100;
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/rhls/master.m3u8", OutputDir = dir, Connections = 2, FileName = "s.ts" }, test.Cfg(dir));
            await PauseAt(job, 6 * 300_000);
            server.RhlsVariant = "other"; server.RhlsDelay = 0;
            int before = Hits("other/");
            await Resume(job);
            var expected = Enumerable.Range(0, 20).SelectMany(i => RhlsPlain("other", i)).ToArray();
            var f = Path.Combine(dir, "s.ts");
            test.Check("HLS checkpoint of another playlist: starts over, byte-exact", job.State == JobState.Completed && File.Exists(f) && File.ReadAllBytes(f).AsSpan().SequenceEqual(expected) && Hits("other/") - before == 20,
                $"{job.State} fetched {Hits("other/") - before} {job.Error}");
            server.RhlsVariant = "plain";
        }
    }

    [Group("dash: pause and resume both tracks, merge without ffmpeg", Exclusive = true)]
    static async Task ResumableDash(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        int Hits(string prefix) => StreamTests.Hits(server, prefix);
        async Task Resume(DownloadJob job) { await job.RunAsync(); }

        // DASH: both tracks download at once and each resumes; the merge then fails (no ffmpeg) and keeps the tracks to compare
        {
            var dir = test.Dir("rdash");
            var cfg = test.Cfg(dir); cfg.FfmpegPath = Path.Combine(dir, "nope.exe");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/rdash/m.mpd", OutputDir = dir, Connections = 2, FileName = "d.mp4" }, cfg);
            server.RhlsDelay = 100;
            await PauseAt(job, 8 * 150_000);
            string vcp = Path.Combine(dir, "d.mp4.v.part.seg"), acp = Path.Combine(dir, "d.mp4.a.part.seg");
            int vd = Done(vcp), ad = Done(acp);
            test.Check("DASH pause: both tracks ran at once and kept their checkpoints", job.State == JobState.Paused && vd is > 0 and < 20 && ad is > 0 and < 20, $"state={job.State} video={vd} audio={ad}");
            server.RhlsDelay = 0;
            int before = Hits("dash/");
            await WithoutPath(() => Resume(job));
            byte[] Track(string k) => RdashPlain($"init-{k}.mp4").Concat(Enumerable.Range(0, 20).SelectMany(i => RdashPlain($"{k}-{i:D3}.m4s"))).ToArray();
            bool Same(string file, byte[] want) => File.Exists(file) && File.ReadAllBytes(file).AsSpan().SequenceEqual(want);
            test.Check("DASH resume: both tracks complete byte-exact", (job.Error ?? "").Contains("ffmpeg not found") && Same(Path.Combine(dir, "d.mp4.v.part"), Track("v")) && Same(Path.Combine(dir, "d.mp4.a.part"), Track("a")), job.Error ?? "");
            test.Check("DASH resume: fetches only the segments the checkpoints lack", Hits("dash/") - before == 40 - vd - ad, $"{Hits("dash/") - before} fetched, {vd}+{ad} kept");
            before = Hits("dash/");
            await WithoutPath(() => Resume(job));
            test.Check("DASH retry after a failed merge: complete tracks are not fetched again", Hits("dash/") == before && (job.Error ?? "").Contains("ffmpeg not found"), $"{Hits("dash/") - before} fetched");
        }
    }

    [Group("dash: a failing track cancels its sibling")]
    static async Task DashSiblingFails(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a track whose sibling fails is cancelled instead of running on, and the sibling's error is the one reported
        {
            var dir = test.Dir("rdash-fail");
            server.RhlsDelay = 500; // the video track alone would take about 10 s
            var sw = Stopwatch.StartNew();
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/rdash-bad/m.mpd", OutputDir = dir, Connections = 1, FileName = "f.mp4" }, test.Cfg(dir));
            await job.RunAsync();
            server.RhlsDelay = 0;
            test.Check("DASH: a failing track cancels its sibling and its error is reported", job.State == JobState.Failed && (job.Error ?? "").Contains("404") && sw.Elapsed.TotalSeconds < 6, $"{sw.Elapsed.TotalSeconds:F1}s {job.Error}");
        }
    }

    [Group("dash: ffmpeg-made stream merged into one file")]
    static async Task DashMerge(TestContext test)
    {
        if (!await test.MediaAsync("DASH merge")) return;
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // DASH (real ffmpeg-generated fragmented MP4, SegmentTemplate + SegmentTimeline), merged into one file
        {
            var dir = test.Dir("dash");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/media/dash/manifest.mpd", OutputDir = dir, Connections = 4, FileName = "d.mp4" }, test.Cfg(dir));
            await job.RunAsync();
            var info = job.State == JobState.Completed ? Media.FfRun("-hide_banner", "-i", job.FilePath!) : "";
            var dec = job.State == JobState.Completed ? Media.FfRun("-v", "error", "-i", job.FilePath!, "-f", "null", "-") : "x";
            test.Check("DASH: video+audio segments fetched, merged into one playable MP4", job.State == JobState.Completed && info.Contains("Video:") && info.Contains("Audio:") && info.Contains("Duration: 00:00:06") && dec.Trim().Length == 0,
                job.Error ?? (dec.Trim().Length > 0 ? dec.Trim() : ""));
            test.Check("DASH: no temp files left behind", Directory.GetFileSystemEntries(dir).Length == 1, string.Join(",", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName)));
        }
    }
}
