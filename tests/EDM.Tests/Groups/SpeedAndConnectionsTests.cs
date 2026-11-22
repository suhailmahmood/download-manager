/// <summary>Speed limits and connection counts changed on running and idle downloads (what the progress window's controls do).</summary>
static class SpeedAndConnectionsTests
{
    /// <summary>A file far too big to finish while the test watches it, unthrottled by the server.</summary>
    const string Big = "/file?mb=800&rate=0";

    [Group("speed and connections: speed limit changed while running", Tier.Slow)]
    static async Task LimitLive(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // set, raise, lower and clear while the download runs; the first step is so slow that a limiter that kept its old reservations would stall the raise
        {
            var dir = test.Dir("limit-live");
            using var m = new DownloadManager(test.Cfg(dir), persist: false);
            var job = m.Add(new DownloadRequest { Url = baseUrl + Big, OutputDir = dir, Connections = 4, FileName = "l.bin", SpeedLimitKBps = 16 });
            await Until(() => job.State == JobState.Downloading);
            await Task.Delay(500);
            var slow = await Mbps(job, 2);
            job.SpeedLimitKBps = 8192; var up = await Mbps(job, 1);
            job.SpeedLimitKBps = 512; await Task.Delay(500); var down = await Mbps(job, 1.5);
            job.SpeedLimitKBps = 0; var free = await Mbps(job, 0.7);
            m.Pause(job); await job.Completion;
            test.Check("limit live: 16 KB/s holds", slow < 0.4, $"{slow:F2} MB/s");
            test.Check("limit live: raising to 8 MB/s takes effect at once", up is > 4 and < 16, $"{up:F2} MB/s");
            test.Check("limit live: lowering to 512 KB/s takes effect", down < 1.2, $"{down:F2} MB/s");
            test.Check("limit live: clearing lifts the cap", free > 20, $"{free:F0} MB/s");
        }
    }

    [Group("speed and connections: global and per-download limit", Tier.Slow)]
    static async Task LimitBoth(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // the lower of the global and the per-download limit wins, whichever it is, and changing either applies to the running download
        {
            var dir = test.Dir("limit-both");
            var cfg = test.Cfg(dir); cfg.SpeedLimitKBps = 512;
            using var m = new DownloadManager(cfg, persist: false);
            var job = m.Add(new DownloadRequest { Url = baseUrl + Big, OutputDir = dir, Connections = 4, FileName = "b.bin" });
            await Until(() => job.State == JobState.Downloading);
            await Task.Delay(500);
            var g = await Mbps(job, 1.5);
            job.SpeedLimitKBps = 8192; await Task.Delay(300); var gWins = await Mbps(job, 1.5);
            cfg.SpeedLimitKBps = 0; m.ApplyConfig(); await Task.Delay(300); var jWins = await Mbps(job, 1);
            cfg.SpeedLimitKBps = 16384; m.ApplyConfig(); job.SpeedLimitKBps = 512; await Task.Delay(500); var jLower = await Mbps(job, 1.5);
            m.Pause(job); await job.Completion;
            test.Check("limit both: global alone", g < 1.2, $"{g:F2} MB/s");
            test.Check("limit both: global lower than the download's", gWins < 1.2, $"{gWins:F2} MB/s");
            test.Check("limit both: download's alone after clearing the global", jWins is > 4 and < 16, $"{jWins:F2} MB/s");
            test.Check("limit both: download's lower than the global", jLower < 1.2, $"{jLower:F2} MB/s");
        }
    }

    [Group("speed and connections: limit saved with the list")]
    static async Task LimitSaved(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // the limit is saved with the list
        {
            var dir = test.Dir("limit-save"); var data = test.Dir("limit-save-data");
            var m1 = new DownloadManager(test.Cfg(dir), data);
            var job = m1.Add(new DownloadRequest { Url = baseUrl + "/file?mb=4", OutputDir = dir, FileName = "s.bin" }, start: false);
            job.SpeedLimitKBps = 300; m1.Save(); var id = job.Id; m1.Dispose();
            using var m2 = new DownloadManager(test.Cfg(dir), data);
            var back = m2.Find(id);
            test.Check("limit saved: survives a restart", back is { SpeedLimitKBps: 300 } && back.Request.SpeedLimitKBps == 300, $"{back?.SpeedLimitKBps}");
        }
    }

    [Group("speed and connections: limits on HLS, DASH and pair", Tier.Slow)]
    static async Task LimitKinds(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // HLS, DASH and a video+audio pair obey the per-download limit and the global one (about 3.6-4 MB each).
        // Every job has a limiter of its own, so all six run at once; load only makes a job slower, never faster than its limit.
        server.RhlsDelay = 0;
        string[] urls = { "/hls/index.m3u8", "/rdash/m.mpd", "/file?mb=2&rate=0" };
        string[] names = { "HLS", "DASH", "pair" };
        async Task<double> Timed(int i, string sub, int kbps, SpeedLimiter? global)
        {
            var dir = test.Dir($"limit-kind{i}-{sub}");
            var cfg = test.Cfg(dir); cfg.FfmpegPath = Path.Combine(dir, "nope.exe"); // the merge is not under test
            var rq = new DownloadRequest { Url = baseUrl + urls[i], AudioUrl = i == 2 ? baseUrl + urls[i] : null, OutputDir = dir, Connections = 2, FileName = "k.bin", SpeedLimitKBps = kbps };
            var sw = Stopwatch.StartNew();
            await new DownloadJob(rq, cfg, global).RunAsync();
            return sw.Elapsed.TotalSeconds;
        }
        var own = Enumerable.Range(0, 3).Select(i => Timed(i, "own", 1024, null)).ToArray();
        var glob = Enumerable.Range(0, 3).Select(i => Timed(i, "global", 0, new SpeedLimiter { BytesPerSecond = 2048 * 1024 })).ToArray();
        await Task.WhenAll(own.Concat(glob));
        for (int i = 0; i < 3; i++)
        {
            test.Check($"limit {names[i]}: per-download 1 MB/s", own[i].Result > 2.8, $"{own[i].Result:F1}s");
            test.Check($"limit {names[i]}: global 2 MB/s", glob[i].Result > 1.4, $"{glob[i].Result:F1}s");
        }
    }

    [Group("speed and connections: connection count of a running download", Tier.Slow)]
    static async Task SetConnections(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // connection count on a running download: 4, then 8, then 2, seen by the server; one job, same file, byte-exact.
        // Each count settles, then the most requests the server had open at once is read over a window; the file (56 MB at
        // 2 MB/s per connection) outlasts the three windows with room to spare.
        {
            var dir = test.Dir("setconn");
            using var m = new DownloadManager(test.Cfg(dir), persist: false);
            var job = m.Add(new DownloadRequest { Url = baseUrl + "/conc?mb=56&rate=2097152", OutputDir = dir, Connections = 4, FileName = "c.bin" });
            int Live() => Volatile.Read(ref server.ConcLive);
            int Peak(int reset) { var p = Volatile.Read(ref server.ConcPeak); Interlocked.Exchange(ref server.ConcPeak, reset); return p; }
            await Until(() => job.State == JobState.Downloading && Live() >= 4);
            await Task.Delay(500); Peak(Live()); await Task.Delay(800); int p4 = Peak(Live());
            m.SetConnections(job, 8);
            await Until(() => Live() >= 8 && job.State == JobState.Downloading);
            await Task.Delay(500); int a8 = job.ActiveConnections; Peak(Live()); await Task.Delay(800); int p8 = Peak(Live());
            m.SetConnections(job, 2);
            await Until(() => Live() <= 2 && job.State == JobState.Downloading);
            await Task.Delay(1000); Peak(Live()); await Task.Delay(800); int p2 = Peak(Live()); int a2 = job.ActiveConnections;
            bool done = await Until(() => job.State == JobState.Completed || job.State == JobState.Failed, 90000);
            test.Check("set connections: 4 on the server", p4 == 4, $"{p4}");
            test.Check("set connections: 8 after raising, shown as 8 active", p8 == 8 && a8 == 8, $"server {p8}, active {a8}");
            test.Check("set connections: 2 after lowering, shown as 2 active", p2 == 2 && a2 == 2, $"server {p2}, active {a2}");
            test.Check("set connections: finishes as the same single job, byte-exact", done && job.State == JobState.Completed && m.Jobs.Count == 1 && Verify(job.FilePath, 56L * 1024 * 1024), $"{job.State} {job.Error} jobs={m.Jobs.Count}");
        }
    }

    [Group("speed and connections: connection count of an idle download")]
    static async Task SetConnectionsIdle(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a stopped or waiting download only stores the number, clamped
        {
            var dir = test.Dir("setconn-idle");
            var cfg = test.Cfg(dir); cfg.MaxConcurrentJobs = 1;
            using var m = new DownloadManager(cfg, persist: false);
            var paused = m.Add(new DownloadRequest { Url = baseUrl + "/file?mb=4&i=1", OutputDir = dir, FileName = "i1.bin" }, start: false);
            m.SetConnections(paused, 6); var six = paused.Request.Connections; var st1 = paused.State;
            m.SetConnections(paused, 999); var cap = paused.Request.Connections;
            m.SetConnections(paused, -3); var low = paused.Request.Connections;
            test.Check("set connections: Paused keeps the number, clamped to 1..64", six == 6 && cap == 64 && low == 1 && st1 == JobState.Paused, $"{six} {cap} {low} {st1}");
            var run = m.Add(new DownloadRequest { Url = baseUrl + "/conc?mb=8&rate=1048576", OutputDir = dir, Connections = 2, FileName = "i2.bin" });
            var waiting = m.Add(new DownloadRequest { Url = baseUrl + "/file?mb=4&i=3", OutputDir = dir, FileName = "i3.bin" });
            m.SetConnections(waiting, 3);
            test.Check("set connections: Queued keeps the number and stays queued", waiting.Request.Connections == 3 && waiting.State == JobState.Queued, $"{waiting.Request.Connections} {waiting.State}");
            m.Pause(run); m.Pause(waiting); await run.Completion;
        }
    }

    [Group("speed and connections: restarted download keeps its slot", Tier.Slow)]
    static async Task RestartSlot(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a restart for a new connection count keeps the slot against an older download waiting behind MaxConcurrentJobs
        {
            var dir = test.Dir("setconn-slot");
            var cfg = test.Cfg(dir); cfg.MaxConcurrentJobs = 1;
            using var m = new DownloadManager(cfg, persist: false);
            var a = m.Add(new DownloadRequest { Url = baseUrl + "/conc?mb=6&rate=1048576", OutputDir = dir, Connections = 4, FileName = "a.bin" });
            await Until(() => a.State == JobState.Downloading);
            var b = m.Add(new DownloadRequest { Url = baseUrl + "/file?mb=2&slot=1", OutputDir = dir, Connections = 1, FileName = "b.bin" }, createdUtc: DateTime.UtcNow.AddHours(-1));
            await Task.Delay(300);
            m.SetConnections(a, 2);
            bool stole = false;
            while (true)
            {
                var bs = b.State; var asx = a.State; // b first: if b has started, a must already be done
                if (bs is JobState.Probing or JobState.Downloading or JobState.Completed && asx != JobState.Completed) stole = true;
                if (asx == JobState.Completed || asx == JobState.Failed) break;
                await Task.Delay(20);
            }
            await Until(() => b.State == JobState.Completed, 30000);
            test.Check("set connections: the restarted download keeps its slot", !stole && a.State == JobState.Completed && b.State == JobState.Completed && Verify(a.FilePath, 6L * 1024 * 1024), $"stole={stole} {a.State} {b.State}");
        }
    }

    [Group("speed and connections: restart vs remove, pause and dispose")]
    static async Task RestartEnds(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a connection-count restart does not outlive a Remove, a Pause or a Dispose.
        // A restart would begin as soon as the stopped run ends, so the run's end plus a moment is long enough to see one.
        static async Task AfterRun(DownloadJob j) { await j.Completion; await Task.Delay(300); }
        {
            var dir = test.Dir("restart-remove");
            using var m = new DownloadManager(test.Cfg(dir), persist: false);
            var jr = m.Add(new DownloadRequest { Url = baseUrl + "/conc?mb=48&rate=1048576", OutputDir = dir, Connections = 4, FileName = "rr.bin" });
            await Until(() => jr.State == JobState.Downloading);
            m.SetConnections(jr, 8);
            await m.RemoveAsync(jr.Id, true);
            await AfterRun(jr);
            test.Check("restart: Remove right after a connection change leaves no running job and no files",
                m.Jobs.Count == 0 && jr.State == JobState.Paused && !Directory.EnumerateFileSystemEntries(dir).Any(), $"{jr.State} jobs={m.Jobs.Count} files={Directory.GetFileSystemEntries(dir).Length}");

            var dir2 = test.Dir("restart-pause");
            var jp = m.Add(new DownloadRequest { Url = baseUrl + "/conc?mb=48&rate=1048576", OutputDir = dir2, Connections = 4, FileName = "rp.bin" });
            await Until(() => jp.State == JobState.Downloading);
            m.SetConnections(jp, 8); m.Pause(jp);
            await AfterRun(jp);
            test.Check("restart: Pause right after a connection change stays paused", jp.State == JobState.Paused, $"{jp.State}");
            m.Pause(jp); await jp.Completion;
        }
        {
            var dir = test.Dir("restart-dispose");
            var m = new DownloadManager(test.Cfg(dir), persist: false);
            var jdis = m.Add(new DownloadRequest { Url = baseUrl + "/conc?mb=48&rate=1048576", OutputDir = dir, Connections = 4, FileName = "rd.bin" });
            await Until(() => jdis.State == JobState.Downloading);
            m.SetConnections(jdis, 8);
            m.Dispose();
            await AfterRun(jdis);
            test.Check("restart: Dispose right after a connection change does not start a new run", jdis.State == JobState.Paused, $"{jdis.State}");
        }
    }
}
