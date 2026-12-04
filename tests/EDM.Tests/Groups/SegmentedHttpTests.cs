/// <summary>Plain HTTP downloads through the segmented engine: connections, fallbacks, resume, replaced files, retries, limits and stalls.</summary>
static class SegmentedHttpTests
{
    [Group("http: N=1, N=8, no-range fallback, close-delimited body")]
    static async Task Basics(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // correctness and fallback; the speedup is measured in "http: speedup under a per-connection cap"
        server.Conns.Clear();
        var (j1, t1) = await test.Run(baseUrl + "/file?rate=8388608", 1, "n1");
        test.Check("N=1 completes + byte-exact", j1.State == JobState.Completed && Verify(j1.FilePath, Size), $"{t1:F1}s {j1.Error}");

        server.Conns.Clear();
        var (j8, t8) = await test.Run(baseUrl + "/file", 8, "n8");
        test.Check("N=8 completes + byte-exact", j8.State == JobState.Completed && Verify(j8.FilePath, Size), $"{t8:F1}s {j8.Error}");
        test.Check("N=8 uses ~8 TCP connections", server.Conns.Count >= 5 && server.Conns.Count <= 16, $"{server.Conns.Count} connections");

        server.Conns.Clear();
        var (jn, tn) = await test.Run(baseUrl + "/norange?rate=8388608", 8, "norange");
        test.Check("no-range server: falls back to 1 stream, byte-exact", jn.State == JobState.Completed && Verify(jn.FilePath, Size) && server.Conns.Count == 1, $"{tn:F1}s conns={server.Conns.Count} {jn.Error}");

        server.Conns.Clear();
        var (jd, _) = await test.Run(baseUrl + "/norange-drop", 8, "norange-drop");
        test.Check("no-range server drops mid-body: retry restarts at byte 0, byte-exact", jd.State == JobState.Completed && Verify(jd.FilePath, 4L * 1024 * 1024), $"{jd.State} {jd.Error}");

        {
            // a close-delimited body cannot prove it is complete, so the job says so; a known length does not
            var dir = test.Dir("closedelim");
            // Kestrel chunks such responses itself, so serve the raw bytes: status line, "Connection: close", no length, body, close
            var raw = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); raw.Start();
            _ = Task.Run(async () =>
            {
                using var cl = await raw.AcceptTcpClientAsync(); var ns = cl.GetStream();
                var rd = new byte[4096]; await ns.ReadAsync(rd);
                await ns.WriteAsync(System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Type: application/octet-stream\r\n\r\n"));
                await ns.WriteAsync(new byte[16 * 64 * 1024]);
            });
            var jc = new DownloadJob(new DownloadRequest { Url = $"http://127.0.0.1:{((System.Net.IPEndPoint)raw.LocalEndpoint).Port}/x", OutputDir = dir, Connections = 1, FileName = "cd.bin" }, test.Cfg(dir));
            await jc.RunAsync(); raw.Stop();
            test.Check("close-delimited body: completes but is flagged size-unverified", jc.State == JobState.Completed && jc.SizeUnverified && new FileInfo(jc.FilePath!).Length == 16 * 64 * 1024, $"{jc.State} unverified={jc.SizeUnverified} {jc.Error}");
            test.Check("known length: not flagged size-unverified", !j1.SizeUnverified && !jn.SizeUnverified);
        }
    }

    [Group("http: speedup under a per-connection cap", Tier.Slow)]
    static async Task Speedup(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // the rate 1 and 8 connections reach once all of them run, over the same window; the file is far too big to end inside it
        async Task<double> Rate(int n)
        {
            var dir = test.Dir("speedup" + n);
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + $"/file?mb=64&rate=1048576&n={n}", OutputDir = dir, Connections = n }, test.Cfg(dir));
            var run = job.Start();
            await Until(() => job.ActiveConnections >= n || run.IsCompleted);
            await Task.Delay(300);
            var mbps = await Mbps(job, 1.5);
            job.Stop(); await run;
            return mbps;
        }
        double r1 = await Rate(1), r8 = await Rate(8);
        test.Check("N=8 >= 4x faster than N=1 under per-connection cap", r8 / r1 >= 4, $"speedup {r8 / r1:F1}x ({r1:F2} vs {r8:F2} MB/s)");
    }

    [Group("http: no-range retries back off")]
    static async Task Backoff(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a non-ranged restart at byte 0 that dies at the same byte is no progress: retries must back off, not reset and hammer the server.
        // With this run's back-off (30 ms doubling per failure, at most 500 ms) about 6 requests fit in 1.5 s; resetting after each restart makes it about 25. The bound leaves room for a slow machine.
        var dir = test.Dir("norange-always");
        var ja = new DownloadJob(new DownloadRequest { Url = baseUrl + "/norange-always-drop?rate=0", OutputDir = dir, Connections = 1 }, test.Cfg(dir));
        var ta = ja.Start();
        await Task.Delay(1500);
        int hits = Volatile.Read(ref server.AlwaysDropHits);
        ja.Stop(); await ta;
        test.Check("no-range server that always drops at the same byte: retries back off (a restart that reaches no further byte does not reset the failure count)", hits <= 12, $"{hits} requests in 1.5 s");

        // a connection cut after it brought bytes resumes at once; only failures in a row without progress wait, doubling up to the cap
        var d = Enumerable.Range(1, 8).Select(SegmentedHttp.RetryDelay).ToArray();
        test.Check("retry delay: the first retry goes at once, then doubles up to the cap",
            d[0] == TimeSpan.Zero && d[1] > TimeSpan.Zero && d[2] == 2 * d[1] && d[7] == SegmentedHttp.RetryDelayCap,
            string.Join(", ", d.Select(x => x.TotalMilliseconds)));
    }

    [Group("http: pause and resume")]
    static async Task PauseResume(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // pause + resume (same process)
        {
            var dir = test.Dir("resume");
            DownloadJob Mk() => new(new DownloadRequest { Url = baseUrl + "/file?x=1", OutputDir = dir, Connections = 2, FileName = "r.bin" }, test.Cfg(dir));
            var a = await StopAt(Mk());
            var stateExists = File.Exists(Path.Combine(dir, "r.bin.part.fdl"));
            test.Check("pause leaves .part + checkpoint file", a.State == JobState.Paused && stateExists, $"state={a.State} frac={a.Fraction:P0}");
            Interlocked.Exchange(ref server.Served, 0);
            var b = Mk(); await b.RunAsync();
            test.Check("resume completes + byte-exact", b.State == JobState.Completed && Verify(Path.Combine(dir, "r.bin"), Size), b.Error ?? "");
            test.Check("resume fetched < 85% of file again", Interlocked.Read(ref server.Served) < Size * 0.85, $"{Interlocked.Read(ref server.Served) * 100.0 / Size:F0}% re-served");
            test.Check("checkpoint + .part removed after completion", !File.Exists(Path.Combine(dir, "r.bin.part.fdl")) && !File.Exists(Path.Combine(dir, "r.bin.part")));
        }

        {
            // a new job for a different URL with the same name and size must not adopt the other URL's partial
            var dir = test.Dir("resume-other");
            var a = await StopAt(new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=8&x=1", OutputDir = dir, Connections = 2, FileName = "s.bin" }, test.Cfg(dir)));
            var b = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=8&x=2", OutputDir = dir, Connections = 2, FileName = "s.bin" }, test.Cfg(dir));
            await b.RunAsync();
            test.Check("partial of another URL with same name + size is not adopted", a.State == JobState.Paused && b.State == JobState.Completed && b.FilePath != Path.Combine(dir, "s.bin")
                && File.Exists(Path.Combine(dir, "s.bin.part.fdl")), $"{a.State} {b.FilePath}");
        }
    }

    [Group("http: file replaced while paused or mid-download")]
    static async Task Replaced(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // stale resume data (file replaced on the server while paused)
        {
            var dir = test.Dir("replaced"); Interlocked.Exchange(ref server.Ver, 1);
            DownloadJob Mk() => new(new DownloadRequest { Url = baseUrl + "/file?rep=1", OutputDir = dir, Connections = 2, FileName = "x.bin" }, test.Cfg(dir));
            await StopAt(Mk());
            Interlocked.Exchange(ref server.Ver, 2); // server now has different content with a different ETag
            var b = Mk(); await b.RunAsync();
            test.Check("resume against replaced file restarts clean (no mixed content)", b.State == JobState.Completed && Verify(b.FilePath, Size, 2), b.Error ?? "");
            Interlocked.Exchange(ref server.Ver, 1);
        }

        // file replaced mid-download, connections dropping so ranged retries hit the new file (24 MB: each connection's share outlasts the drop at 3 MB)
        {
            var dir = test.Dir("midflip"); server.ArmFlip();
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=24&flip=1&abortKB=3072&rate=0", OutputDir = dir, Connections = 4 }, test.Cfg(dir));
            await job.RunAsync();
            test.Check("file replaced mid-download: detected, restarted, final content is one consistent version", job.State == JobState.Completed && Verify(job.FilePath, (24L << 20) + TestServer.SwapGrowth, 2), $"{job.Error}");
            Interlocked.Exchange(ref server.Ver, 1);
        }

        // file replaced before the first connection's retry at byte 0, which the server answers with 200 to its If-Range request
        {
            var (job, _) = await test.Run(baseUrl + "/swap0?rate=0", 2, "swap0");
            test.Check("file replaced, retry at byte 0 answered with 200 after a 206 probe: detected, restarted, one consistent version",
                job.State == JobState.Completed && Verify(job.FilePath, (4L << 20) + TestServer.SwapGrowth, 2), $"{job.State} {job.Error}");
        }

        // a CDN whose edges give the same file different ETags: the 0- probe and the later ranges disagree, the size is the same
        {
            var (job, _) = await test.Run(baseUrl + "/etag-edges?mb=8&rate=0&holdMs=300", 8, "etagedges");
            test.Check("validators differ between edges but the size matches: completes byte-exact, no restart",
                job.State == JobState.Completed && Verify(job.FilePath, 8L << 20), $"{job.State} {job.Error}");
        }
    }

    [Group("http: dropped connections, 429 and 403")]
    static async Task Retries(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // dropped connections (24 MB: each connection's share is longer than the 2 MB after which it is killed)
        {
            var (job, secs) = await test.Run(baseUrl + "/file?mb=24&abortKB=2048&rate=0", 4, "flaky");
            test.Check("connections killed every 2 MB: retried with Range, byte-exact", job.State == JobState.Completed && Verify(job.FilePath, 24L << 20), $"{secs:F1}s {job.Error}");
        }

        // server answers 429 beyond 4 connections
        {
            Interlocked.Exchange(ref server.MaxInflight, 0);
            var (job, secs) = await test.Run(baseUrl + "/limited?mb=8&rate=2097152", 8, "limited");
            test.Check("429 beyond 4 connections: backs off, still completes byte-exact", job.State == JobState.Completed && Verify(job.FilePath, 8L * 1024 * 1024), $"{secs:F1}s {job.Error}");
        }

        // server answers 403 beyond 2 connections, long before the first connection has a buffer's worth on disk
        {
            Interlocked.Exchange(ref server.CappedRefused, 0);
            var (job, secs) = await test.Run(baseUrl + "/capped?mb=8&rate=2097152", 8, "capped");
            test.Check("403 beyond 2 connections: the connection cap is lowered, still completes byte-exact",
                job.State == JobState.Completed && Verify(job.FilePath, 8L << 20) && server.CappedRefused > 0, $"{secs:F1}s refused={server.CappedRefused} {job.Error}");
        }

        // a link refused with 403 for its first requests, then served (a fresh video CDN link)
        {
            var (job, secs) = await test.Run(baseUrl + "/forbidden-first?key=two&refuse=2&mb=2&rate=0", 4, "forbidden-two");
            test.Check("probe refused with 403 twice, then served: retried, completes byte-exact",
                job.State == JobState.Completed && Verify(job.FilePath, 2L << 20) && server.ForbiddenHits["two"] >= 3, $"{secs:F1}s hits={server.ForbiddenHits["two"]} {job.Error}");
        }
        {
            var (job, _) = await test.Run(baseUrl + "/forbidden-first?key=always&refuse=1000&mb=2&rate=0", 4, "forbidden-always");
            test.Check("probe refused with 403 every time: fails after 3 retries with the 403",
                job.State == JobState.Failed && (job.Error ?? "").Contains("403") && server.ForbiddenHits["always"] == 4, $"{job.State} hits={server.ForbiddenHits["always"]} {job.Error}");
        }
    }

    [Group("http: speed limit 2 MB/s", Tier.Slow)]
    static async Task SpeedLimit(TestContext test)
    {
        var server = await test.ServerAsync();
        var lim = new SpeedLimiter { BytesPerSecond = 2 * 1024 * 1024 };
        var (job, secs) = await test.Run(server.Url + "/file?mb=8&rate=0", 8, "limit", lim: lim);
        test.Check("speed limit 2 MB/s on 8 MB is honoured (3-7 s)", job.State == JobState.Completed && Verify(job.FilePath, 8L * 1024 * 1024) && secs is > 3 and < 7, $"{secs:F1}s");
    }

    [Group("http: auth, server file time, bad folder, sparse file")]
    static async Task Misc(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // credentials in URL
        {
            var dir = test.Dir("auth");
            var u = new UriBuilder(baseUrl + "/auth/file") { UserName = "user", Password = "p%40ss" }.Uri.ToString();
            var job = new DownloadJob(new DownloadRequest { Url = u, OutputDir = dir }, test.Cfg(dir));
            await job.RunAsync();
            test.Check("http://user:pass@host URL sends Basic auth", job.State == JobState.Completed && new FileInfo(job.FilePath!).Length == 2 * 1024 * 1024, job.Error ?? "");
            var bad = new DownloadJob(new DownloadRequest { Url = baseUrl + "/auth/file", OutputDir = dir }, test.Cfg(dir));
            await bad.RunAsync();
            test.Check("401 without credentials fails with a clear error", bad.State == JobState.Failed && (bad.Error ?? "").Contains("401"), bad.Error ?? "");
        }

        // credentials in the URL reach every connection of a segmented download, and only the URL's host
        {
            var dir = test.Dir("auth-ranged");
            Interlocked.Exchange(ref server.AuthRefused, 0); server.Conns.Clear();
            var u = new UriBuilder(baseUrl + "/auth/ranged?mb=8") { UserName = "user", Password = "p%40ss" }.Uri.ToString();
            var job = new DownloadJob(new DownloadRequest { Url = u, OutputDir = dir, Connections = 4 }, test.Cfg(dir));
            await job.RunAsync();
            test.Check("http://user:pass@host URL on a range server, 4 connections: every connection is authorized, byte-exact",
                job.State == JobState.Completed && Verify(job.FilePath, 8L << 20) && server.AuthRefused == 0 && server.Conns.Count >= 2,
                $"{job.State} refused={server.AuthRefused} conns={server.Conns.Count} {job.Error}");

            var rq = new DownloadRequest { Url = "http://user:pw@a.example/f" };
            bool Sends(string url) { using var m = Http.Build(rq, url); return m.Headers.Authorization != null; }
            test.Check("URL credentials go with later requests to the URL's own host only (not to another host or scheme)",
                Sends("http://a.example/g?x=1") && !Sends("http://b.example/f") && !Sends("https://a.example/f"));
        }

        // server file time
        {
            var root = test.Dir("cat");
            var cfg = new AppConfig { DownloadDir = root, UseServerFileTime = true };
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=1", FileName = "clip.mp4" }, cfg);
            await job.RunAsync();
            var expect = Path.Combine(root, "clip.mp4");
            test.Check("saved straight into the download folder", job.State == JobState.Completed && job.FilePath == expect && File.Exists(expect), job.FilePath ?? job.Error ?? "");
            test.Check("file modified time = server Last-Modified", File.Exists(expect) && File.GetLastWriteTimeUtc(expect) == TestServer.LastModified.UtcDateTime, File.Exists(expect) ? File.GetLastWriteTimeUtc(expect).ToString("u") : "");
        }

        // unwritable target is a clear failure, not a hang
        {
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=1", OutputDir = Path.Combine(test.Root, "x\0bad") }, test.Cfg(test.Root));
            var t = job.RunAsync();
            var done = await Task.WhenAny(t, Task.Delay(15000)) == t;
            test.Check("invalid output folder fails fast with message", done && job.State == JobState.Failed && !string.IsNullOrEmpty(job.Error), job.Error ?? "(timeout)");
        }

        // NTFS far-offset write must not stall (sparse file)
        {
            var probeDir = Path.GetTempPath();
            var isNtfs = new DriveInfo(Path.GetPathRoot(probeDir)!).DriveFormat == "NTFS";
            var p = Path.Combine(probeDir, "edm-sparse-" + Guid.NewGuid().ToString("N")[..6] + ".bin");
            try
            {
                File.WriteAllBytes(p, Array.Empty<byte>());
                var sparse = Sparse.Set(p, true);
                using (var fs = new FileStream(p, FileMode.Open, FileAccess.Write, FileShare.ReadWrite)) fs.SetLength(4L << 30);
                using var h = File.OpenHandle(p, FileMode.Open, FileAccess.Write, FileShare.Read, FileOptions.Asynchronous);
                var sw = Stopwatch.StartNew();
                await RandomAccess.WriteAsync(h, new byte[1 << 20], (4L << 30) - (2 << 20));
                RandomAccess.FlushToDisk(h);
                test.Check($"far-offset write into 4 GB preallocated file is instant ({(isNtfs ? "NTFS" : "non-NTFS")}, sparse={sparse})", sw.Elapsed.TotalSeconds < 2, $"{sw.Elapsed.TotalSeconds:F2}s");
            }
            finally { try { File.Delete(p); } catch { } }
        }
    }

    [Group("http: segmented HTTP as a strategy")]
    static async Task Strategy(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // segmented HTTP as a strategy on its own: fresh, resumed from a partial, fresh again when the validator changed
        int v = Volatile.Read(ref server.Ver);
        const long Len = 8L << 20, Half = 4L << 20;
        var url = baseUrl + "/file?mb=8&strategy=1";
        async Task<(RecordingRun run, List<SourceProblem> guarded)> Fetch(string dir, string? filePath, HttpResume resume)
        {
            var rq = new DownloadRequest { Url = url, OutputDir = dir, Connections = 4, FileName = "h.bin" };
            var run = new RecordingRun(rq, test.Cfg(dir)) { FilePath = filePath };
            var guarded = new List<SourceProblem>();
            var probe = await SegmentedHttp.ProbeAsync(rq, resume.ForceSingle, CancellationToken.None);
            await new SegmentedHttp(run, resume, guarded.Add, TimeSpan.FromSeconds(30)).RunAsync(probe);
            return (run, guarded);
        }
        // what an interrupted run leaves: the first half on disk and a checkpoint that says so
        string Partial(string dir, string validator)
        {
            var ws = DownloadWorkspace.Create(dir, "h.bin");
            using (var f = new FileStream(ws.Part, FileMode.Create)) { f.Write(Gen(0, (int)Half, v)); f.SetLength(Len); }
            ws.SavePart(new PartCheckpoint { Url = url, Total = Len, Validator = validator,
                Segments = { new PartRange { Start = 0, Pos = Half, End = Half }, new PartRange { Start = Half, Pos = Half, End = Len } } }, null);
            return ws.FinalPath;
        }

        var (r1, g1) = await Fetch(test.Dir("http-fresh"), null, new HttpResume());
        var c1 = r1.Calls; int iDown = c1.IndexOf("BeginDownloading ");
        test.Check("HTTP strategy fresh: adopts, sizes and shows the track before downloading, finishing last",
            c1.IndexOf("Adopt") < iDown && c1.IndexOf("SetTotal Video") < iDown && c1.IndexOf("ShowTrack Video") < iDown && c1[^1] == "BeginFinishing", string.Join(" | ", c1.Take(5)));
        test.Check("HTTP strategy fresh: starts at 0, byte-exact, checkpoint gone", r1.Received[0] == 0 && g1.Count == 0 && Verify(r1.FilePath, Len, v) && !File.Exists(r1.FilePath + ".part.fdl"));

        var p2 = Partial(test.Dir("http-resume"), $"\"v{v}\"");
        long servedBefore = Interlocked.Read(ref server.Served);
        var (r2, g2) = await Fetch(Path.GetDirectoryName(p2)!, p2, new HttpResume());
        long sent = Interlocked.Read(ref server.Served) - servedBefore;
        test.Check("HTTP strategy resume: continues from the partial's bytes at the same path, byte-exact", r2.Received[0] == Half && r2.FilePath == p2 && g2.Count == 0 && Verify(p2, Len, v), $"first report {r2.Received[0]}");
        test.Check("HTTP strategy resume: the server sends about the missing half only", sent < Len - Half + (3L << 20), $"{sent} bytes served");

        var p3 = Partial(test.Dir("http-changed"), "\"v-old\"");
        var (r3, g3) = await Fetch(Path.GetDirectoryName(p3)!, p3, new HttpResume());
        test.Check("HTTP strategy, validator changed: asks the guard, then starts fresh at the same path", g3.SequenceEqual(new[] { SourceProblem.FileChanged })
            && r3.Received[0] == 0 && r3.FilePath == p3 && Verify(p3, Len, v), $"guard [{string.Join(",", g3)}] first report {r3.Received[0]}");

        var p4 = Partial(test.Dir("http-trusted"), "\"v-old\"");
        var trust = new HttpResume { TrustSource = true };
        var (r4, g4) = await Fetch(Path.GetDirectoryName(p4)!, p4, trust);
        test.Check("HTTP strategy, trusted source: resumes despite the validator and uses the trust up", r4.Received[0] == Half && g4.Count == 0 && !trust.TrustSource && Verify(p4, Len, v), $"first report {r4.Received[0]}");

        var p5 = Partial(test.Dir("http-forced"), $"\"v{v}\"");
        var forced = new HttpResume { ForceFresh = true };
        var (r5, g5) = await Fetch(Path.GetDirectoryName(p5)!, p5, forced);
        test.Check("HTTP strategy, forced fresh: ignores a good partial and clears the flag", r5.Received[0] == 0 && g5.Count == 0 && !forced.ForceFresh && Verify(p5, Len, v), $"first report {r5.Received[0]}");

        var stopDir = test.Dir("http-stop-after");
        var done = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=1&strategy=2", OutputDir = stopDir }, test.Cfg(stopDir));
        using (var pre = new CancellationTokenSource())
        {
            pre.Cancel();
            await done.RunAsync(pre.Token);
        }
        test.Check("job: a run whose token is canceled before it starts ends Paused without asking the server", done.State == JobState.Paused && done.Total <= 0 && done.FilePath == null, $"{done.State} total {done.Total}");
    }

    [Group("http: checkpoint with a gap is not resumed")]
    static Task GappedCheckpoint(TestContext test)
    {
        const long Len = 1 << 20;
        var ws = DownloadWorkspace.Create(test.Dir("gap"), "g.bin");
        using (var f = new FileStream(ws.Part, FileMode.Create)) f.SetLength(Len);
        var probe = new ProbeResult { Response = new HttpResponseMessage(), FinalUri = new Uri("http://h/g.bin"), Total = Len, Ranges = true };
        bool Resumable(params PartRange[] ranges)
        {
            ws.SavePart(new PartCheckpoint { Url = "http://h/g.bin", Total = Len, Segments = ranges.ToList() }, null);
            return ws.ResumablePart(probe, sameJob: true, trustValidator: false, out _) != null;
        }
        bool whole = Resumable(new PartRange { Start = 0, Pos = 4096, End = Len / 2 }, new PartRange { Start = Len / 2, Pos = Len / 2, End = Len });
        bool gap = Resumable(new PartRange { Start = 0, Pos = 4096, End = Len / 4 }, new PartRange { Start = Len / 2, Pos = Len / 2, End = Len });
        bool overlap = Resumable(new PartRange { Start = 0, Pos = 4096, End = Len / 2 + 4096 }, new PartRange { Start = Len / 2, Pos = Len / 2, End = Len });
        test.Check("checkpoint whose ranges cover the file is resumed; one with a gap or an overlap is not", whole && !gap && !overlap, $"whole {whole} gap {gap} overlap {overlap}");

        // every range done and their sizes add up to the file's, yet [Len/2, 3 Len/4) is missing
        ws.SavePart(new PartCheckpoint { Url = "http://h/g.bin", Total = Len, Segments = {
            new PartRange { Start = 0, Pos = Len / 2, End = Len / 2 }, new PartRange { Start = Len / 4, Pos = Len / 2, End = Len / 2 },
            new PartRange { Start = 3 * Len / 4, Pos = Len, End = Len } } }, null);
        test.Check("complete part: done ranges whose sizes add up to the file's but leave a gap are not committed", ws.CompletePart() == null);
        probe.Response.Dispose();
        return Task.CompletedTask;
    }

    [Group("http: complete partial committed without a request")]
    static async Task CommitOnly(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // all bytes are in the part file but the rename never happened: commit without a request
        {
            var dir = test.Dir("commit-only");
            var first = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=4&c=1", OutputDir = dir, Connections = 2, FileName = "c.bin" }, test.Cfg(dir));
            await first.RunAsync();
            var final = first.FilePath!; long len = new FileInfo(final).Length;
            File.Move(final, final + ".part");
            DownloadWorkspace.Open(final).SavePart(new PartCheckpoint { Url = "x", Total = len, LastModified = TestServer.LastModified, Segments = { new PartRange { Start = 0, Pos = len, End = len } } }, null);
            var rq = new DownloadRequest { Url = "http://127.0.0.1:1/unreachable.bin", OutputDir = dir };
            var j = new DownloadJob(rq, new AppConfig { DownloadDir = dir, UseServerFileTime = true });
            j.Restore(new JobRecord { Id = j.Id, Request = rq, State = JobState.Failed, FilePath = final, Total = len, Downloaded = len });
            await j.RunAsync();
            test.Check("complete partial is committed without any request", j.State == JobState.Completed && Verify(final, len) && !File.Exists(final + ".part") && !File.Exists(final + ".part.fdl"), $"{j.State} {j.Error}");
            test.Check("commit without a request still sets the server file time", File.GetLastWriteTimeUtc(final) == TestServer.LastModified.UtcDateTime, File.GetLastWriteTimeUtc(final).ToString("o"));
        }
    }

    [Group("http: stalled body and silent headers")]
    static async Task Stalls(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        {
            var dir = test.Dir("stall");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/stall", OutputDir = dir, Connections = 1 }, test.Cfg(dir)) { StallTimeout = TimeSpan.FromSeconds(1.5) };
            var sw = Stopwatch.StartNew();
            var run = job.Start();
            bool done = await Task.WhenAny(run, Task.Delay(20000)) == run;
            if (!done) { job.Stop(); await run; }
            test.Check("stall: a server that goes silent mid-body is dropped after the stall timeout and the rest is fetched, byte-exact",
                done && job.State == JobState.Completed && Verify(job.FilePath, 4L * 1024 * 1024) && server.StallHits >= 2 && sw.Elapsed.TotalSeconds >= 1.5,
                $"{job.State} {sw.Elapsed.TotalSeconds:F1}s hits={server.StallHits} {job.Error}");
        }

        {
            var dir = test.Dir("silent-headers");
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/silent-headers", OutputDir = dir, Connections = 2 }, test.Cfg(dir)) { StallTimeout = TimeSpan.FromSeconds(1.5) };
            var run = job.Start();
            bool done = await Task.WhenAny(run, Task.Delay(20000)) == run;
            if (!done) { job.Stop(); await run; }
            test.Check("stall: a request whose response headers never come is dropped after the stall timeout and retried, byte-exact",
                done && job.State == JobState.Completed && Verify(job.FilePath, 4L * 1024 * 1024) && server.SilentHits >= 3, $"{job.State} hits={server.SilentHits} {job.Error}");
        }
    }
}
