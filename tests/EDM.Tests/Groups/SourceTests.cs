/// <summary>A source that changed under a partial: the guard, comparing candidate links, relinking and the resume policy.</summary>
static class SourceTests
{
    /// <summary>Partial size above which a changed source fails the job instead of restarting silently (production: 250 MiB).</summary>
    const long Guard = 1 << 20;

    [Group("source: changed-source guard")]
    static async Task ChangedGuard(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // source-changed guard: a big partial is never discarded silently
        {
            DownloadJob Guarded(string dir, string q) => new(new DownloadRequest { Url = baseUrl + "/file?" + q, OutputDir = dir, Connections = 2, FileName = "g.bin" }, test.Cfg(dir)) { GuardBytes = Guard };

            // the link now returns a web page
            var dirW = test.Dir("guard-web"); Interlocked.Exchange(ref server.Ver, 1);
            var jw = await StopAt(Guarded(dirW, "g=web"));
            var part = jw.FilePath + ".part";
            Interlocked.Exchange(ref server.HtmlMode, 1);
            await jw.RunAsync();
            Interlocked.Exchange(ref server.HtmlMode, 0);
            test.Check("guard: expired link (web page) with a big partial fails with a reason and keeps the partial",
                jw.State == JobState.Failed && jw.Problem == SourceProblem.WebPage && File.Exists(part) && File.Exists(part + ".fdl"), $"{jw.State} {jw.Problem} {jw.Error}");

            // candidate links
            var same = await SourceCheck.CompareAsync(jw, new DownloadRequest { Url = baseUrl + "/file?g=new" }, default);
            test.Check("guard: same size and same bytes in the sampled pieces is the same file, verified", same.Same && same.Verified, $"{same}");
            var small = await SourceCheck.CompareAsync(jw, new DownloadRequest { Url = baseUrl + "/file?mb=10" }, default);
            test.Check("guard: different size is a different file", !small.Same, $"{small}");
            Interlocked.Exchange(ref server.Ver, 2);
            var other = await SourceCheck.CompareAsync(jw, new DownloadRequest { Url = baseUrl + "/file?g=new" }, default);
            Interlocked.Exchange(ref server.Ver, 1);
            test.Check("guard: same size but different bytes is a different file", !other.Same, $"{other}");
            var nr = await SourceCheck.CompareAsync(jw, new DownloadRequest { Url = baseUrl + "/norange" }, default);
            test.Check("guard: server without ranges compares by size only and says it could not verify", nr.Same && !nr.Verified, $"{nr}");
            Interlocked.Exchange(ref server.HtmlMode, 1);
            var page = await SourceCheck.CompareAsync(jw, new DownloadRequest { Url = baseUrl + "/file?g=new" }, default);
            Interlocked.Exchange(ref server.HtmlMode, 0);
            test.Check("guard: a candidate that is a web page is a different file", !page.Same, $"{page}");

            // same file under a new link: continues from the partial, byte-exact
            jw.TakeLink(new DownloadRequest { Url = baseUrl + "/file?g=new" }, RelinkKind.SameFile);
            await jw.RunAsync();
            test.Check("guard: same file under a new link resumes and finishes byte-exact", jw.State == JobState.Completed && jw.Problem == SourceProblem.None && Verify(jw.FilePath, Size), $"{jw.State} {jw.Error}");

            // the file on the server changed while paused
            var dirC = test.Dir("guard-changed"); Interlocked.Exchange(ref server.Ver, 1);
            var jc = await StopAt(Guarded(dirC, "g=chg"));
            Interlocked.Exchange(ref server.Ver, 2);
            await jc.RunAsync();
            test.Check("guard: replaced file with a big partial fails with a reason and keeps the partial",
                jc.State == JobState.Failed && jc.Problem == SourceProblem.FileChanged && File.Exists(jc.FilePath + ".part"), $"{jc.State} {jc.Problem} {jc.Error}");
            jc.DiscardPartial();
            test.Check("guard: discarding forgets the partial", jc.FilePath == null && jc.Problem == SourceProblem.None && Directory.GetFiles(dirC).Length == 0);
            await jc.RunAsync();
            test.Check("guard: start from the beginning downloads the new file byte-exact", jc.State == JobState.Completed && Verify(jc.FilePath, Size, 2), $"{jc.State} {jc.Error}");
            Interlocked.Exchange(ref server.Ver, 1);

            // below the threshold the silent restart stays
            var dirS = test.Dir("guard-small"); Interlocked.Exchange(ref server.Ver, 1);
            var js = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?g=small", OutputDir = dirS, Connections = 2, FileName = "s.bin" }, test.Cfg(dirS)) { GuardBytes = 1L << 40 };
            await StopAt(js);
            Interlocked.Exchange(ref server.Ver, 2);
            await js.RunAsync();
            Interlocked.Exchange(ref server.Ver, 1);
            test.Check("guard: a partial below the threshold restarts silently", js.State == JobState.Completed && Verify(js.FilePath, Size, 2), $"{js.State} {js.Error}");

            // flipped mid-download (24 MB: each connection's share outlasts the drop at 3 MB)
            var dirM = test.Dir("guard-mid"); Interlocked.Exchange(ref server.Ver, 1); Interlocked.Exchange(ref server.Flipped, 0);
            var jm = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=24&flip=1&abortKB=3072&rate=0", OutputDir = dirM, Connections = 4 }, test.Cfg(dirM)) { GuardBytes = 64 * 1024 };
            await jm.RunAsync();
            test.Check("guard: file replaced mid-download with a big partial fails with a reason", jm.State == JobState.Failed && jm.Problem == SourceProblem.FileChanged, $"{jm.State} {jm.Problem} {jm.Error}");
            Interlocked.Exchange(ref server.Ver, 1);
        }
    }

    [Group("source: comparing and relinking")]
    static async Task Relink(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        DownloadJob Partial(string dir, string q) => new(new DownloadRequest { Url = baseUrl + "/file?" + q, OutputDir = dir, Connections = 2, FileName = "g.bin" }, test.Cfg(dir)) { GuardBytes = Guard };

        // a comparison against a server that never answers ends with an error instead of waiting forever (this run's SourceCheck.CheckTimeout: 3 s)
        var dirA = test.Dir("relink-add"); var dataA = test.Dir("relink-add-data");
        var ja = await StopAt(Partial(dirA, "r=1"));
        {
            var dead = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); dead.Start();
            var held = new List<System.Net.Sockets.TcpClient>();
            _ = Task.Run(async () => { try { while (true) held.Add(await dead.AcceptTcpClientAsync()); } catch { } });
            var sw = Stopwatch.StartNew(); Exception? err = null;
            try { await SourceCheck.CompareAsync(ja, new DownloadRequest { Url = $"http://127.0.0.1:{((System.Net.IPEndPoint)dead.LocalEndpoint).Port}/x" }, default); } catch (Exception e) { err = e; }
            dead.Stop(); foreach (var h in held) h.Dispose();
            test.Check("compare: a server that never answers gives a timeout error", err is TimeoutException && sw.Elapsed.TotalSeconds < 6, $"{err?.GetType().Name} {sw.Elapsed.TotalSeconds:F1}s");
            using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
            Exception? err2 = null;
            try { await SourceCheck.CompareAsync(ja, new DownloadRequest { Url = baseUrl + "/file?r=1" }, cancelled.Token); } catch (Exception e) { err2 = e; }
            test.Check("compare: cancelling by the caller stays a cancellation, not a timeout", err2 is OperationCanceledException, $"{err2?.GetType().Name}");
        }

        // a browser download with a new URL for a failed download that now serves the same file continues that job
        {
            var rec = new JobRecord { Id = "relink01", Request = ja.Request, State = JobState.Failed, FilePath = ja.FilePath, Total = ja.Total, Downloaded = ja.Downloaded, Failure = new JobFailure(FailureKind.SourceChanged, "web page") { Problem = SourceProblem.WebPage }, CreatedUtc = DateTime.UtcNow };
            File.WriteAllText(Path.Combine(dataA, "jobs.json"), System.Text.Json.JsonSerializer.Serialize(new List<JobRecord> { rec }));
            using var m = new DownloadManager(test.Cfg(dirA), dataA);
            var ipc = new IpcServer(m);
            async Task<string?> AddViaIpc(DownloadRequest rq, bool start) { var o = Protocol.AddRequest(rq); o["start"] = start; var r = await ipc.RespondAsync(o.ToJsonString()); return (bool?)r["ok"] == true ? (string?)r["id"] : null; }

            var idDifferent = await AddViaIpc(new DownloadRequest { Url = baseUrl + "/file?mb=10", FileName = "g.bin" }, false);
            test.Check("relink add: a URL serving a different file becomes a new job", idDifferent != null && idDifferent != "relink01" && m.Jobs.Count == 2 && m.Find("relink01")!.State == JobState.Failed, $"{idDifferent} jobs={m.Jobs.Count}");
            var idOther = await AddViaIpc(new DownloadRequest { Url = baseUrl + "/file?r=3", FileName = "other.bin" }, false);
            test.Check("relink add: another file name never matches the failed job", idOther != null && idOther != "relink01" && m.Jobs.Count == 3 && m.Find("relink01")!.State == JobState.Failed, $"{idOther} jobs={m.Jobs.Count}");

            var id = await AddViaIpc(new DownloadRequest { Url = baseUrl + "/file?r=2", FileName = "g.bin" }, true);
            var job = m.Find("relink01")!;
            await Until(() => job.State is JobState.Completed or JobState.Failed, 30000);
            test.Check("relink add: same file under a new URL resumes the failed job, same id, reply carries that id", id == "relink01" && m.Jobs.Count == 3, $"{id} jobs={m.Jobs.Count}");
            test.Check("relink add: the resumed job finishes byte-exact and without a Problem", job.State == JobState.Completed && job.Problem == SourceProblem.None && Verify(job.FilePath, Size), $"{job.State} {job.Error}");
        }
    }

    [Group("source: a sampled piece that fails")]
    static async Task SampleFails(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        var dir = test.Dir("sample-fails");
        var job = await StopAt(new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?sf=1", OutputDir = dir, Connections = 2, FileName = "sf.bin" }, test.Cfg(dir)));
        long total = job.Total;

        // a server that reports the right size for the first request ("bytes=0-") and answers each sampled piece as `mode` says:
        // 0 = 503, 1 = drops the connection, 2 = 200 with the whole file (ignores the range)
        int mode = 0;
        var stub = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0); stub.Start();
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var c = await stub.AcceptTcpClientAsync();
                    _ = Task.Run(async () =>
                    {
                        using (c)
                        {
                            var s = c.GetStream(); var head = new StringBuilder(); var buf = new byte[4096];
                            while (!head.ToString().Contains("\r\n\r\n")) { int n = await s.ReadAsync(buf); if (n == 0) return; head.Append(Encoding.ASCII.GetString(buf, 0, n)); }
                            bool first = head.ToString().Contains("range: bytes=0-\r\n", StringComparison.OrdinalIgnoreCase);
                            int m = Volatile.Read(ref mode);
                            if (!first && m == 1) return;
                            var reply = first ? $"HTTP/1.1 206 Partial Content\r\nContent-Type: application/octet-stream\r\nContent-Range: bytes 0-{total - 1}/{total}\r\nContent-Length: {total}\r\n"
                                : m == 0 ? "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n"
                                : $"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: {total}\r\n";
                            await s.WriteAsync(Encoding.ASCII.GetBytes(reply + "Connection: close\r\n\r\n"));
                        }
                    });
                }
            }
            catch { }
        });
        var url = $"http://127.0.0.1:{((System.Net.IPEndPoint)stub.LocalEndpoint).Port}/sf.bin";
        async Task<(SourceMatch? M, Exception? E)> Compare(int m)
        {
            Volatile.Write(ref mode, m);
            try { return (await SourceCheck.CompareAsync(job, new DownloadRequest { Url = url }, default), null); }
            catch (Exception e) { return (null, e); }
        }
        try
        {
            var busy = await Compare(0);
            test.Check("compare: a 503 on a sampled piece after the sizes match is a failed check, not the same file", busy.M == null && busy.E is HttpRequestException, $"{busy.M} {busy.E?.GetType().Name}");
            var dropped = await Compare(1);
            test.Check("compare: a dropped connection on a sampled piece is a failed check, not the same file", dropped.M == null && dropped.E is HttpRequestException or IOException, $"{dropped.M} {dropped.E?.GetType().Name}");
            var whole = await Compare(2);
            test.Check("compare: a server that answers a piece with the whole file is the same size, unverified", whole.M is { Same: true, Verified: false }, $"{whole.M} {whole.E?.GetType().Name}");
        }
        finally { stub.Stop(); }
    }

    [Group("source: failure classification")]
    static async Task Failures(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // one classification where the run ends; decisions read it, not the text
        {
            var disk = JobFailure.From(new InsufficientSpaceException(@"not enough disk space on C:\: need 401 MB, free 3 MB"));
            test.Check("failure: a disk-space message containing 401 is a disk failure, not a login need", !disk.NeedsLogin && disk.Kind == FailureKind.Disk && disk.Message.Contains("401 MB"), $"{disk}");
            var write = JobFailure.From(new FatalDownloadException("write failed: disk full", new IOException("disk full")));
            test.Check("failure: a failed write is a disk failure", write.Kind == FailureKind.Disk, $"{write}");
            var stalled = JobFailure.From(new RetryExhaustedException("download stalled: server stopped sending data"));
            test.Check("failure: network retries that ran out are RetriesExhausted, with or without an inner error", stalled.Kind == FailureKind.RetriesExhausted, $"{stalled}");
            var http = JobFailure.From(new HttpRequestException("HTTP 401", null, System.Net.HttpStatusCode.Unauthorized));
            test.Check("failure: HTTP 401 carries its status, needs a login, and keeps the shown text", http is { Kind: FailureKind.Http, HttpStatus: 401, NeedsLogin: true, Message: "HTTP 401 Unauthorized" }, $"{http}");
            var src = JobFailure.From(new SourceChangedException(SourceProblem.FileChanged, "changed"));
            test.Check("failure: a source change carries its problem", src is { Kind: FailureKind.SourceChanged, Problem: SourceProblem.FileChanged }, $"{src}");

            var dir = test.Dir("auth-typed");
            var bad = new DownloadJob(new DownloadRequest { Url = baseUrl + "/auth/file", OutputDir = dir }, test.Cfg(dir));
            await bad.RunAsync();
            test.Check("failure: a real 401 run is classified as a login need, Error text unchanged", bad.State == JobState.Failed && bad.Failure is { NeedsLogin: true } && bad.Error == "HTTP 401 Unauthorized", $"{bad.Failure} {bad.Error}");
        }
    }

    [Group("source: pair whose video changed")]
    static async Task PairChanged(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a video+audio pair whose video track's file changed under a big partial: the job fails with the track's problem
        {
            var dir = test.Dir("pair-changed"); Interlocked.Exchange(ref server.Ver, 1); Interlocked.Exchange(ref server.Flipped, 0);
            var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=24&flip=1&abortKB=3072&rate=0&pp=1", AudioUrl = baseUrl + "/conc?mb=2", OutputDir = dir, Connections = 4, FileName = "pp.mp4" }, test.Cfg(dir)) { GuardBytes = 64 * 1024 };
            await job.RunAsync();
            Interlocked.Exchange(ref server.Ver, 1);
            test.Check("pair: a track whose source changed fails the job with Problem FileChanged and a typed failure",
                job.State == JobState.Failed && job.Problem == SourceProblem.FileChanged && job.Failure is { Kind: FailureKind.SourceChanged, Problem: SourceProblem.FileChanged }, $"{job.State} {job.Problem} {job.Failure}");

            // the file check of such a job compares each track with the partial of the nested job that fetches it
            var same = await SourceCheck.CompareAsync(job, job.Request, default);
            test.Check("pair source check: the original file again is the same, compared byte by byte", same is { Same: true, Verified: true }, $"{same}");
            Interlocked.Exchange(ref server.Ver, 2);
            var other = await SourceCheck.CompareAsync(job, job.Request, default);
            Interlocked.Exchange(ref server.Ver, 1);
            test.Check("pair source check: a different video file is different", other is { Same: false }, $"{other}");
            var noAudio = await SourceCheck.CompareAsync(job, new DownloadRequest { Url = job.Request.Url }, default);
            var pws = DownloadWorkspace.Open(job.FilePath!);
            test.Check("pair source check: a link without the audio URL matches only when the audio track has no partial to lose", noAudio.Same == (File.Exists(pws.TrackFile(Track.Audio)) || pws.TrackJob(Track.Audio).PartBytesDone() <= 0), $"{noAudio}");
        }
    }

    [Group("source: resume policy")]
    static async Task Policy(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // jobs restored from jobs.json: one with a guarded partial and the "file changed" problem, one with an expired link, two plain ones
        var dirP = test.Dir("policy"); var dataP = test.Dir("policy-data");
        var src0 = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?pol=1", OutputDir = dirP, Connections = 2, FileName = "pol.bin" }, test.Cfg(dirP)) { GuardBytes = Guard };
        await StopAt(src0);
        var part = src0.FilePath + ".part";
        JobRecord Rec(string id, string url, JobState st, SourceProblem pr, string? file = null) => new()
        {
            Id = id, Request = new DownloadRequest { Url = url, OutputDir = dirP, Connections = 2, FileName = file != null ? Path.GetFileName(file) : id + ".bin" }, State = st, FilePath = file,
            Total = file != null ? src0.Total : -1, Downloaded = file != null ? src0.Downloaded : 0, CreatedUtc = DateTime.UtcNow,
            Failure = pr == SourceProblem.None ? null : new JobFailure(FailureKind.SourceChanged, "source problem") { Problem = pr },
        };
        File.WriteAllText(Path.Combine(dataP, "jobs.json"), System.Text.Json.JsonSerializer.Serialize(new List<JobRecord>
        {
            Rec("changed1", baseUrl + "/busy", JobState.Failed, SourceProblem.FileChanged, src0.FilePath),
            Rec("webpage1", "http://127.0.0.1:1/w.bin", JobState.Failed, SourceProblem.WebPage),
            Rec("plain001", "http://127.0.0.1:1/p.bin", JobState.Failed, SourceProblem.None),
            Rec("paused01", "http://127.0.0.1:1/q.bin", JobState.Paused, SourceProblem.None),
        }));
        using (var m = new DownloadManager(test.Cfg(dirP), dataP))
        {
            var changed = m.Find("changed1")!; var web = m.Find("webpage1")!;
            var ran = new HashSet<string>();
            m.JobChanged += j => { if (j.State == JobState.Queued) lock (ran) ran.Add(j.Id); };

            int n = m.ResumeAll();
            test.Check("resume all: problem jobs are skipped, the others are queued",
                n == 2 && ran.SetEquals(new[] { "plain001", "paused01" }) && changed.State == JobState.Failed && changed.Problem == SourceProblem.FileChanged && web.State == JobState.Failed && web.Problem == SourceProblem.WebPage,
                $"n={n} ran={string.Join(",", ran)} {changed.State} {web.State}");
            test.Check("resume all: the rule the tray uses to enable the item agrees with what the click does",
                !DownloadManager.ResumesUnattended(changed) && !DownloadManager.ResumesUnattended(web));

            var ipc = new IpcServer(m);
            var reply = await ipc.RespondAsync(Protocol.Request("resume", "changed1").ToJsonString());
            test.Check("pipe resume: a job with a source problem is not resumed and the reply says why", (bool?)reply["ok"] == false && changed.State == JobState.Failed && ((string?)reply["error"] ?? "").Contains("changed"), reply.ToJsonString());

            m.Add(new DownloadRequest { Url = baseUrl + "/busy", OutputDir = dirP });
            test.Check("add of the same URL does not resume a job with a source problem", changed.State == JobState.Failed && !ran.Contains("changed1") && m.Jobs.Count == 4, $"{changed.State} jobs={m.Jobs.Count}");

            // the check cannot reach the file (503): a check failure, never "different", nothing deleted, nobody asked
            bool asked = false;
            var r = await m.ResumeByHandAsync(changed, _ => { asked = true; return Task.FromResult(true); });
            test.Check("resume by hand: a server error during the file check is a check failure, not a different file",
                r.Step == ResumeStep.CheckFailed && r.Error != null && !asked && changed.State == JobState.Failed && changed.Problem == SourceProblem.FileChanged && File.Exists(part) && File.Exists(part + ".fdl"),
                $"{r} asked={asked} {changed.State}");
            changed.Request.Url = "http://127.0.0.1:1/gone.bin";
            r = await m.ResumeByHandAsync(changed, _ => { asked = true; return Task.FromResult(true); });
            test.Check("resume by hand: an unreachable server is a check failure and keeps the partial", r.Step == ResumeStep.CheckFailed && !asked && File.Exists(part), $"{r}");

            var rw = await m.ResumeByHandAsync(web);
            test.Check("resume by hand: an expired link asks for a new one", rw.Step == ResumeStep.NeedsLink && web.State == JobState.Failed, $"{rw}");

            // the server now serves a different file: the user is asked; declining keeps the partial
            changed.Request.Url = baseUrl + "/file?pol=1";
            Interlocked.Exchange(ref server.Ver, 2);
            r = await m.ResumeByHandAsync(changed, _ => { asked = true; return Task.FromResult(false); });
            Interlocked.Exchange(ref server.Ver, 1);
            test.Check("resume by hand: a different file asks, and a no keeps the job Failed with its partial",
                r.Step == ResumeStep.Kept && asked && changed.State == JobState.Failed && File.Exists(part), $"{r} {changed.State}");

            // the same file again: resumes without asking and finishes byte-exact
            asked = false;
            r = await m.ResumeByHandAsync(changed, _ => { asked = true; return Task.FromResult(true); });
            await Until(() => changed.State is JobState.Completed or JobState.Failed, 30000);
            test.Check("resume by hand: the same file resumes without a question and finishes byte-exact", r.Step == ResumeStep.Resumed && !asked && changed.State == JobState.Completed && Verify(changed.FilePath, Size), $"{r} {changed.State} {changed.Error}");
            foreach (var j in m.Jobs) m.Pause(j);
            await Task.WhenAll(m.Jobs.Select(j => j.Completion));
        }
    }
}
