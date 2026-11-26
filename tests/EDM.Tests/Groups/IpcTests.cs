/// <summary>Engine protocol, pipes, engine ownership and the native host whitelist.</summary>
static class IpcTests
{
    [Group("ipc: native host whitelist")]
    static async Task NativeHost(TestContext test)
    {
        // native host whitelist
        {
            var J = (string x) => System.Text.Json.Nodes.JsonNode.Parse(x)!.AsObject();
            test.Check("native host refuses shutdown", !Protocol.Sanitize(J("{\"cmd\":\"shutdown\"}"), out _));
            test.Check("native host refuses outputDir", !Protocol.Sanitize(J("{\"cmd\":\"add\",\"url\":\"http://x\",\"outputDir\":\"C:/x\"}"), out _));
            foreach (var local in new[] { "list", "pause", "resume", "remove", "getConfig", "setConfig", "show" })
                test.Check($"native host refuses {local}", !Protocol.Sanitize(J($"{{\"cmd\":\"{local}\"}}"), out _));
            test.Check("native host lets addPage through", Protocol.Sanitize(J("{\"cmd\":\"addPage\",\"url\":\"http://x\"}"), out _));
            var fm = J("{\"cmd\":\"formats\",\"url\":\"https://www.youtube.com/watch?v=a\",\"audioTags\":\"acont=dubbed-auto:lang=de\"}");
            test.Check("native host lets audioTags through for formats", Protocol.Sanitize(fm, out _) && (string?)fm["audioTags"] == "acont=dubbed-auto:lang=de");
        }
    }

    [Group("ipc: request/reply protocol")]
    static async Task RequestReply(TestContext test)
    {
        // engine protocol: requests through the server's request/reply entry (no pipe), manager keeps nothing on disk
        {
            var dir = test.Dir("ipc");
            using var mgr = new DownloadManager(test.Cfg(dir), persist: false);
            var srv = new IpcServer(mgr);
            async Task<System.Text.Json.Nodes.JsonObject> Ask(string json) => (await srv.RespondAsync(json)).AsObject();
            bool Ok(System.Text.Json.Nodes.JsonObject r) => (bool?)r["ok"] == true;
            string Err(System.Text.Json.Nodes.JsonObject r) => (string?)r["error"] ?? "";

            test.Check("ipc ping", Ok(await Ask("{\"cmd\":\"ping\"}")));
            test.Check("ipc unknown command is an error", Err(await Ask("{\"cmd\":\"nope\"}")) == "unknown cmd");
            test.Check("ipc malformed request is an error reply, not an exception", !Ok(await Ask("not json")));
            test.Check("ipc add refuses non-http", Err(await Ask("{\"cmd\":\"add\",\"url\":\"file:///c:/x\"}")) == "only http(s) URLs");
            test.Check("ipc add refuses missing url", Err(await Ask("{\"cmd\":\"add\"}")) == "url missing");
            test.Check("ipc add refuses relative outputDir", Err(await Ask("{\"cmd\":\"add\",\"url\":\"http://h/x\",\"outputDir\":\"rel\"}")).Contains("outputDir"));
            test.Check("ipc add refuses UNC outputDir", Err(await Ask("{\"cmd\":\"add\",\"url\":\"http://h/x\",\"outputDir\":\"\\\\\\\\srv\\\\share\"}")).Contains("outputDir"));
            test.Check("ipc add refuses non-http audioUrl", Err(await Ask("{\"cmd\":\"add\",\"url\":\"http://h/x\",\"audioUrl\":\"ftp://h/a\"}")) == "only http(s) URLs");
            test.Check("ipc addPage refuses non-http", Err(await Ask("{\"cmd\":\"addPage\",\"url\":\"ftp://h/x\"}")) == "only http(s) URLs");
            test.Check("ipc formats refuses missing url", Err(await Ask("{\"cmd\":\"formats\"}")) == "url missing");
            test.Check("ipc addFormat refuses non-http", Err(await Ask("{\"cmd\":\"addFormat\",\"url\":\"ftp://h/x\",\"formatId\":\"1\"}")) == "only http(s) URLs");
            test.Check("ipc refresh needs a url", Err(await Ask("{\"cmd\":\"refresh\",\"id\":\"x\"}")) == "url missing");
            var added = await Ask("{\"cmd\":\"add\",\"url\":\"http://h.invalid/f.bin\",\"start\":false,\"cookie\":\"secret=1\",\"headers\":{\"X-A\":\"b\"}}");
            var id = (string?)added["id"] ?? "";
            test.Check("ipc add (start:false) returns an id and queues the job", Ok(added) && id.Length > 0 && mgr.Find(id) != null && mgr.Find(id)!.Request.Headers["X-A"] == "b");
            var list = await Ask("{\"cmd\":\"list\"}");
            var row = list["jobs"]!.AsArray().Select(x => x!.AsObject()).FirstOrDefault(x => (string?)x["id"] == id);
            test.Check("ipc list shape", Ok(list) && row != null && new[] { "id", "url", "state", "file", "total", "downloaded", "fraction", "speed", "connections", "error" }.All(k => row.ContainsKey(k)));
            test.Check("ipc list does not carry the cookie", !list.ToJsonString().Contains("secret=1"));
            test.Check("ipc limit sets a job's speed limit", Ok(await Ask($"{{\"cmd\":\"limit\",\"id\":\"{id}\",\"kbps\":-9}}")) && mgr.Find(id)!.SpeedLimitKBps == 0
                && Ok(await Ask($"{{\"cmd\":\"limit\",\"id\":\"{id}\",\"kbps\":250}}")) && mgr.Find(id)!.SpeedLimitKBps == 250);
            test.Check("ipc connections sets a job's connections", Ok(await Ask($"{{\"cmd\":\"connections\",\"id\":\"{id}\",\"n\":3}}")) && mgr.Find(id)!.Request.Connections == 3);
            test.Check("ipc pause and resume on an unknown id are ok no-ops", Ok(await Ask("{\"cmd\":\"pause\",\"id\":\"zzz\"}")) && Ok(await Ask("{\"cmd\":\"resume\",\"id\":\"zzz\"}")));
            var gc = await Ask("{\"cmd\":\"getConfig\"}");
            test.Check("ipc getConfig shape", Ok(gc) && new[] { "connections", "downloadDir", "speedLimitKBps", "maxConcurrentJobs", "videoCodec", "videoQuality" }.All(k => gc.ContainsKey(k)) && gc.Count == 7);
            var sc2 = await Ask("{\"cmd\":\"setConfig\",\"connections\":999,\"speedLimitKBps\":120,\"maxConcurrentJobs\":0}");
            test.Check("ipc setConfig clamps, applies the limit and replies with the new config",
                (int)sc2["connections"]! == 64 && (int)sc2["maxConcurrentJobs"]! == 1 && (int)sc2["speedLimitKBps"]! == 120 && mgr.Limiter.BytesPerSecond == 120 * 1024);
            test.Check("ipc remove drops the job", Ok(await Ask($"{{\"cmd\":\"remove\",\"id\":\"{id}\"}}")) && mgr.Find(id) == null);
            var shown = 0; var down = 0; srv.OnShow = () => shown++; srv.OnShutdown = () => down++;
            test.Check("ipc show and shutdown raise their callbacks", Ok(await Ask("{\"cmd\":\"show\"}")) && Ok(await Ask("{\"cmd\":\"shutdown\"}")) && shown == 1 && down == 1);
        }
    }

    [Group("ipc: pipes")]
    static async Task Pipes(TestContext test)
    {
        // one pipe, many requests (the native relay keeps its pipes open between messages)
        {
            using var mgr = new DownloadManager(test.Cfg(test.Dir("ipc-conn")), persist: false);
            using var stop = new CancellationTokenSource();
            var pipeName = "EDM-test-conn-" + Guid.NewGuid().ToString("N");
            var run = new IpcServer(mgr, pipeName).RunAsync(stop.Token);
            var replies = new ConcurrentQueue<string>(); // filled by the talking task, which may still run after the wait gives up
            var pipe = await IpcClient.ConnectAsync(5000, pipeName);
            if (pipe != null)
            {
                await using var c = new IpcConnection(pipe);
                var talk = Task.Run(async () =>
                {
                    for (int i = 0; i < 3; i++) replies.Enqueue(await c.RequestAsync("{\"cmd\":\"ping\"}"));
                    replies.Enqueue(await c.RequestAsync("{\"cmd\":\"nope\"}"));
                });
                await Task.WhenAny(talk, Task.Delay(5000));
            }
            var got = replies.ToArray();
            test.Check("ipc connection: one pipe carries several requests, each reply read in order", got.Length == 4 && got.Take(3).All(r => r.Contains("\"ok\":true")) && got[3].Contains("unknown cmd"),
                string.Join(" | ", got));
            stop.Cancel();
            try { await run; } catch { }
        }

        // the server serves on after clients that connect and leave at once, and a stop closes the connections still open
        {
            using var mgr = new DownloadManager(test.Cfg(test.Dir("ipc-stop")), persist: false);
            using var stop = new CancellationTokenSource();
            var pipeName = "EDM-test-stop-" + Guid.NewGuid().ToString("N");
            var run = new IpcServer(mgr, pipeName).RunAsync(stop.Token);
            for (int i = 0; i < 5; i++) { await using var gone = await IpcClient.ConnectAsync(5000, pipeName); }
            var pipe = await IpcClient.ConnectAsync(5000, pipeName);
            string? first = null; Exception? after = null;
            if (pipe != null)
            {
                await using var c = new IpcConnection(pipe);
                first = await c.RequestAsync("{\"cmd\":\"ping\"}").WaitAsync(TimeSpan.FromSeconds(5));
                stop.Cancel();
                try { await run; } catch { }
                await Task.Delay(100);
                try { await c.RequestAsync("{\"cmd\":\"ping\"}").WaitAsync(TimeSpan.FromSeconds(5)); } catch (Exception e) { after = e; }
            }
            test.Check("ipc server: serves on after clients that connect and leave at once", first?.Contains("\"ok\":true") == true, first ?? "no answer");
            test.Check("ipc server: a stop closes the connections still open", after is IOException, after?.GetType().Name ?? "answered");
        }
    }

    [Group("ipc: engine ownership and takeover")]
    static async Task Ownership(TestContext test)
    {
        // engine ownership: claim, handover from a running engine to a new owner, give-up on timeout
        {
            var dirA = test.Dir("takeover");
            File.WriteAllText(Path.Combine(dirA, "jobs.json"), System.Text.Json.JsonSerializer.Serialize(new[]
            {
                new { Id = "run1", State = (int)JobState.Downloading }, new { Id = "q1", State = (int)JobState.Queued },
                new { Id = "done1", State = (int)JobState.Completed }, new { Id = "p1", State = (int)JobState.Paused },
            }));
            test.Check("active job ids: running and queued only", DownloadManager.ActiveJobIds(dirA).SetEquals(new[] { "run1", "q1" }));
            test.Check("active job ids: missing or corrupt file is empty", DownloadManager.ActiveJobIds(Path.Combine(dirA, "nope")).Count == 0);

            var old = new EngineHost("-tkov" + TestContext.RunTag, dirA);
            var oldReady = new ManualResetEventSlim(); var oldGone = new ManualResetEventSlim(); var asked = 0;
            var oldThread = new Thread(() =>
            {
                // the old engine: owns the mutex, serves the pipe, and on "shutdown" stops and lets go (same thread owns the mutex)
                using var mgr = new DownloadManager(test.Cfg(dirA), persist: false);
                using var stop = new CancellationTokenSource();
                var srv = new IpcServer(mgr, old.PipeName) { OnShutdown = () => { Interlocked.Increment(ref asked); stop.CancelAfter(200); } };
                old.TryOwn();
                var run = srv.RunAsync(stop.Token);
                oldReady.Set();
                try { run.Wait(); } catch { }
                old.Release();
                oldGone.Set();
            }) { IsBackground = true }; // a failed takeover leaves it waiting: it must not keep the test process alive
            oldThread.Start();
            oldReady.Wait();
            var rival = new EngineHost("-tkov" + TestContext.RunTag, dirA);
            test.Check("second claim on an owned engine is refused", old.OwnsEngine && !rival.TryOwn() && !rival.OwnsEngine);
            test.Check("engine running is seen through the pipe", rival.IsEngineRunning());
            var ok = await rival.TakeOverAsync(TimeSpan.FromSeconds(10));
            test.Check("takeover: old engine asked to leave, new owner holds the engine", ok && rival.OwnsEngine && asked == 1 && oldGone.IsSet, $"{ok} asked={asked}");
            test.Check("takeover: jobs the old engine was running are reported for resume", rival.ResumeIds.SetEquals(new[] { "run1", "q1" }), string.Join(",", rival.ResumeIds));
            rival.Release();
            test.Check("released engine can be claimed again", new EngineHost("-tkov" + TestContext.RunTag, dirA) is var again && again.TryOwn() && again.OwnsEngine);

            // an owner that never lets go (no pipe to ask): takeover gives up and reports no resume ids
            var stuck = new EngineHost("-tkov2" + TestContext.RunTag, dirA);
            var hold = new ManualResetEventSlim(); var held = new ManualResetEventSlim();
            var stuckThread = new Thread(() => { stuck.TryOwn(); held.Set(); hold.Wait(); stuck.Release(); }) { IsBackground = true };
            stuckThread.Start(); held.Wait();
            var taker = new EngineHost("-tkov2" + TestContext.RunTag, dirA);
            var sw2 = Stopwatch.StartNew();
            var got = await taker.TakeOverAsync(TimeSpan.FromMilliseconds(600));
            test.Check("takeover gives up after the timeout, owns nothing, resumes nothing", !got && !taker.OwnsEngine && taker.ResumeIds.Count == 0 && sw2.ElapsedMilliseconds is >= 500 and < 3000, $"{got} {sw2.ElapsedMilliseconds}ms");
            hold.Set(); stuckThread.Join();

            // ownership is held on a thread of its own: claimed on one thread, released from another, claimable again
            var hop = new EngineHost("-tkov3" + TestContext.RunTag, dirA);
            await Task.Run(() => hop.TryOwn());
            await Task.Run(() => hop.Release());
            var hop2 = new EngineHost("-tkov3" + TestContext.RunTag, dirA);
            test.Check("ownership claimed on one thread is released from another", !hop.OwnsEngine && hop2.TryOwn());
            hop2.Release();

            // the daemon mutex can exist with no owner (another process keeps a handle open, or its owner died holding it): it is free to claim
            var free = new EngineHost("-tkov4" + TestContext.RunTag, dirA);
            using (var handle = new Mutex(false, free.DaemonMutexName))
            {
                test.Check("an existing mutex that nobody holds can be claimed", free.TryOwn());
                free.Release();
                var dead = new Thread(() => { var m = new Mutex(false, free.DaemonMutexName); m.WaitOne(); }); // ends without letting go
                dead.Start(); dead.Join();
                var heir = new EngineHost("-tkov4" + TestContext.RunTag, dirA);
                test.Check("a mutex whose owner died holding it can be claimed", heir.TryOwn());
                heir.Release();
            }
        }
    }

    [Group("ipc: engine session")]
    static async Task Session(TestContext test)
    {
        // engine session: what a GUI or "edm serve" gets when it starts the engine
        {
            var dirS = test.Dir("session");
            using (var seed = new DownloadManager(test.Cfg(dirS), dirS)) seed.Add(new DownloadRequest { Url = "http://127.0.0.1:1/kept.bin", OutputDir = dirS }, false);
            var listFile = Path.Combine(dirS, "jobs.json");
            var saved = File.ReadAllText(listFile);

            // another engine holds on and never answers: the session does not own the engine, so it serves nothing and saves nothing
            var holder = new EngineHost("-sess" + TestContext.RunTag, dirS);
            holder.TryOwn();
            var late = await EngineSession.TakeOverAsync(new EngineHost("-sess" + TestContext.RunTag, dirS), test.Cfg(dirS), TimeSpan.FromMilliseconds(300));
            test.Check("session without the engine: says so, and still shows the saved list", !late.OwnsEngine && late.Problems.Any(p => p.Title.Contains("still running")) && late.Manager.Jobs.Count == 1,
                string.Join("|", late.Problems.Select(p => p.Title)));
            late.Manager.Add(new DownloadRequest { Url = "http://127.0.0.1:1/extra.bin", OutputDir = dirS }, false);
            var lateServing = late.Start(new IpcServer(late.Manager, "EDM-ipc-sess" + TestContext.RunTag), CancellationToken.None);
            test.Check("session without the engine: nothing is served", lateServing.IsCompleted && !IpcClient.IsListening("EDM-ipc-sess" + TestContext.RunTag));
            late.Dispose();
            test.Check("session without the engine: the running engine's jobs.json is left as it was", File.ReadAllText(listFile) == saved);
            test.Check("session without the engine: is refused once more by an open session's claim", EngineSession.TryOpen(new EngineHost("-sess" + TestContext.RunTag, dirS), test.Cfg(dirS)) == null);
            holder.Release();

            // the engine is free: the session owns it, serves the pipe, and saves its list
            using var stop = new CancellationTokenSource();
            var own = EngineSession.TryOpen(new EngineHost("-sess" + TestContext.RunTag, dirS), test.Cfg(dirS))!;
            var serving = own.Start(new IpcServer(own.Manager, "EDM-ipc-sess" + TestContext.RunTag), stop.Token);
            var up = false;
            for (int i = 0; i < 50 && !(up = IpcClient.IsListening("EDM-ipc-sess" + TestContext.RunTag)); i++) await Task.Delay(50);
            test.Check("session with the engine: owns it, reports no problem and serves the pipe", own.OwnsEngine && own.Problems.Count == 0 && up);
            own.Manager.Add(new DownloadRequest { Url = "http://127.0.0.1:1/new.bin", OutputDir = dirS }, false);
            stop.Cancel();
            try { await serving; } catch { }
            own.Dispose();
            var free = new EngineHost("-sess" + TestContext.RunTag, dirS);
            test.Check("session with the engine: its list is saved and the engine is free again", File.ReadAllText(listFile).Contains("new.bin") && free.TryOwn());
            free.Release();
        }
    }
}
