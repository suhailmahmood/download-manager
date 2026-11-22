/// <summary>The download manager: persistence of jobs and history, the queue, keep-awake and job lifecycle.</summary>
static class ManagerTests
{
    [Group("manager: unfinished downloads survive a restart")]
    static async Task Restart(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // manager: restart persistence (unfinished downloads survive closing the app)
        {
            var dir = test.Dir("persist"); var data = test.Dir("persist-data");
            var m1 = new DownloadManager(test.Cfg(dir), data);
            var job = m1.Add(new DownloadRequest { Url = baseUrl + "/file?p=1", OutputDir = dir, Connections = 2, FileName = "p.bin" });
            var id = job.Id;
            await Until(() => job.Fraction >= 0.3 || job.State is JobState.Completed or JobState.Failed, 60000, 50);
            m1.Dispose(); // like quitting the app mid-download
            var m2 = new DownloadManager(test.Cfg(dir), data);
            var back = m2.Find(id);
            test.Check("unfinished download is back after restart, paused with progress", back is { State: JobState.Paused, Downloaded: > 0 }, $"state={back?.State} downloaded={back?.Downloaded}");
            m2.Resume(back!);
            await back!.Completion.WaitAsync(TimeSpan.FromSeconds(60));
            test.Check("restored download resumes + byte-exact", back.State == JobState.Completed && Verify(Path.Combine(dir, "p.bin"), Size), back.Error ?? "");
            m2.Dispose();
        }
    }

    [Group("manager: queue limit")]
    static async Task Queue(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // queue limit
        {
            var dir = test.Dir("queue");
            var cfg = test.Cfg(dir); cfg.MaxConcurrentJobs = 2;
            using var m = new DownloadManager(cfg, persist: false);
            var jobs = Enumerable.Range(0, 4).Select(i => m.Add(new DownloadRequest { Url = baseUrl + $"/file?mb=3&q={i}", OutputDir = dir, Connections = 1, FileName = $"q{i}.bin" })).ToList();
            int peak = 0; var sw = Stopwatch.StartNew();
            while (jobs.Any(j => j.State is not (JobState.Completed or JobState.Failed)) && sw.Elapsed.TotalSeconds < 60)
            {
                peak = Math.Max(peak, jobs.Count(j => j.State is JobState.Probing or JobState.Downloading));
                await Task.Delay(25);
            }
            var ok = jobs.All(j => j.State == JobState.Completed) && Enumerable.Range(0, 4).All(i => Verify(Path.Combine(dir, $"q{i}.bin"), 3L * 1024 * 1024));
            test.Check("queue: 4 jobs, at most 2 at a time, all byte-exact", ok && peak == 2, $"peak={peak} {sw.Elapsed.TotalSeconds:F1}s");
        }
    }

    [Group("manager: secrets encrypted at rest")]
    static async Task Secrets(TestContext test)
    {
        // passwords and cookies in jobs.json are encrypted at rest and come back intact
        {
            var dir = Path.Combine(test.Root, "secret"); Directory.CreateDirectory(dir);
            var m1 = new DownloadManager(test.Cfg(dir), dir);
            var rq = new DownloadRequest { Url = "http://127.0.0.1:1/never.bin", OutputDir = dir, Cookie = "sid=topsecretcookie" };
            rq.Headers["Authorization"] = "Basic dG9wc2VjcmV0cGFzcw==";
            m1.Add(rq, false);
            m1.Dispose();
            var raw = File.ReadAllText(Path.Combine(dir, "jobs.json"));
            var m2 = new DownloadManager(test.Cfg(dir), dir);
            var back = m2.Jobs.FirstOrDefault()?.Request;
            test.Check("jobs.json holds no plain password or cookie", !raw.Contains("dG9wc2VjcmV0") && !raw.Contains("topsecretcookie") && raw.Contains("dpapi:"));
            test.Check("encrypted password and cookie load back intact", back?.Headers["Authorization"] == "Basic dG9wc2VjcmV0cGFzcw==" && back.Cookie == "sid=topsecretcookie");
            m2.Dispose();
        }
    }

    [Group("manager: history file")]
    static async Task History(TestContext test)
    {
        // history.jsonl: removing finished entries appends short markers (no rewrite); a mostly-dead file is compacted at the next start
        {
            var dir = Path.Combine(test.Root, "hist"); Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "history.jsonl");
            var lines = Enumerable.Range(0, 150).Select(i =>
                "{\"Id\":\"h" + i.ToString("D4") + "\",\"Request\":{\"Url\":\"http://127.0.0.1:1/f" + i + ".bin\"},\"State\":4,\"FilePath\":null,\"Total\":10,\"Downloaded\":10,\"CreatedUtc\":\"2026-01-01T00:" + (i / 60).ToString("D2") + ":" + (i % 60).ToString("D2") + "Z\"}").ToArray();
            File.WriteAllLines(file, lines);
            var original = File.ReadAllText(file);
            var m1 = new DownloadManager(test.Cfg(dir), dir);
            test.Check("history loads every finished entry", m1.Jobs.Count == 150, m1.Jobs.Count.ToString());
            foreach (var j in m1.Jobs.Take(30).ToList()) await m1.RemoveAsync(j.Id, false);
            m1.Dispose();
            var after = File.ReadAllText(file);
            test.Check("removing 30 entries only appends markers", after.StartsWith(original) && after.Split('\n', StringSplitOptions.RemoveEmptyEntries).Count(l => l.StartsWith("{\"del\"")) == 30);
            var m2 = new DownloadManager(test.Cfg(dir), dir);
            test.Check("removed entries stay gone after a restart", m2.Jobs.Count == 120 && m2.Jobs.All(j => string.CompareOrdinal(j.Id, "h0030") >= 0), m2.Jobs.Count.ToString());
            foreach (var j in m2.Jobs.Take(30).ToList()) await m2.RemoveAsync(j.Id, false);
            m2.Dispose();
            var m3 = new DownloadManager(test.Cfg(dir), dir);
            var compact = File.ReadAllLines(file);
            test.Check("a mostly-dead history is compacted at startup", m3.Jobs.Count == 90 && compact.Length == 90 && !compact.Any(l => l.StartsWith("{\"del\"")), $"{m3.Jobs.Count} jobs, {compact.Length} lines");
            test.Check("the compacted history replaces the file whole, leaving no temporary file", File.ReadAllText(file).EndsWith('\n') && !File.Exists(file + ".tmp"));
            m3.Dispose();
        }

        // history.jsonl and jobs.json: a save cut off between the history append and the jobs.json rewrite leaves a job in both;
        // the finished record wins. An engine that only reads the data folder never compacts the history.
        {
            var dir = test.Dir("hist-dup");
            var rq = new DownloadRequest { Url = "http://127.0.0.1:1/dup.bin" };
            File.WriteAllText(Path.Combine(dir, "jobs.json"), System.Text.Json.JsonSerializer.Serialize(new List<JobRecord>
                { new() { Id = "dup00001", Request = rq, State = JobState.Downloading, Total = 10, Downloaded = 5, CreatedUtc = DateTime.UtcNow } }));
            var dead = Enumerable.Range(0, 120).Select(i => "{\"del\":\"gone" + i + "\"}");
            var histLines = dead.Append(System.Text.Json.JsonSerializer.Serialize(new JobRecord { Id = "dup00001", Request = rq, State = JobState.Completed, Total = 10, Downloaded = 10, CreatedUtc = DateTime.UtcNow })).ToArray();
            File.WriteAllLines(Path.Combine(dir, "history.jsonl"), histLines);
            var ro = new DownloadManager(test.Cfg(dir), dir, readOnly: true);
            test.Check("a job in both jobs.json and the history loads once, finished", ro.Jobs.Count == 1 && ro.Jobs[0].State == JobState.Completed, string.Join(",", ro.Jobs.Select(j => j.State)));
            test.Check("a read-only engine leaves the history uncompacted", File.ReadAllLines(Path.Combine(dir, "history.jsonl")).Length == histLines.Length);
            ro.Dispose();
        }
    }

    [Group("manager: DPAPI calls at load and save", Exclusive = true)]
    static async Task SealCost(TestContext test)
    {
        // persistence cost: finished history stays encrypted at startup, saves encrypt only changed values
        {
            var dir = Path.Combine(test.Root, "sealcost"); Directory.CreateDirectory(dir);
            const string cookie = "sid=historycookie", auth = "Basic aGlzdG9yeQ==";
            string sc = Secret.Seal(cookie)!, sa = Secret.Seal(auth)!;
            var lines = Enumerable.Range(0, 5000).Select(i => System.Text.Json.JsonSerializer.Serialize(new JobRecord
            {
                Id = "s" + i.ToString("D4"), State = JobState.Completed, Total = 10, Downloaded = 10, CreatedUtc = new DateTime(2026, 1, 1).AddSeconds(i),
                Request = new DownloadRequest { Url = "http://127.0.0.1:1/s" + i + ".bin", OutputDir = dir, Cookie = sc, Headers = new(StringComparer.OrdinalIgnoreCase) { ["Authorization"] = sa } },
            }));
            File.WriteAllLines(Path.Combine(dir, "history.jsonl"), lines);
            int calls = Secret.Calls;
            var sw = Stopwatch.StartNew();
            var m = new DownloadManager(test.Cfg(dir), dir);
            sw.Stop();
            test.Check("5000 finished entries load without DPAPI", m.Jobs.Count == 5000 && Secret.Calls == calls, $"{m.Jobs.Count} jobs, {Secret.Calls - calls} DPAPI calls, {sw.ElapsedMilliseconds} ms");

            // redo: the finished job's request is read, the job removed, and the request added again
            var done = m.Jobs[0];
            var rq = done.Request;
            await m.RemoveAsync(done.Id, false);
            var redo = m.Add(rq, false);
            test.Check("redo of a finished entry gets the plain cookie and header", redo.Request.Cookie == cookie && redo.Request.Headers["Authorization"] == auth, redo.Request.Cookie ?? "");

            // a queued job whose values are still sealed is decrypted before it starts
            var paused = m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/late.bin", OutputDir = dir }, false);
            paused.Request.Cookie = sc;
            m.Resume(paused);
            test.Check("resume decrypts a sealed cookie before the job runs", paused.Request.Cookie == cookie, paused.Request.Cookie ?? "");
            m.Pause(paused); await paused.Completion;

            m.Save();
            calls = Secret.Calls;
            m.Save();
            test.Check("a save with unchanged values runs no DPAPI", Secret.Calls == calls, $"{Secret.Calls - calls} DPAPI calls");
            redo.Request.Cookie = "sid=changed";
            m.Save();
            test.Check("a changed cookie is encrypted once", Secret.Calls == calls + 1, $"{Secret.Calls - calls} DPAPI calls");
            m.Dispose();

            var raw = File.ReadAllText(Path.Combine(dir, "jobs.json"));
            var m2 = new DownloadManager(test.Cfg(dir), dir);
            var back = m2.Find(redo.Id)?.Request;
            test.Check("redone entry saves encrypted and loads back plain (no double encryption)",
                !raw.Contains("historycookie") && !raw.Contains("sid=changed") && back?.Cookie == "sid=changed" && back.Headers["Authorization"] == auth, back?.Cookie ?? "missing");
            m2.Dispose();
        }
    }

    [Group("manager: keep awake")]
    static async Task AwakeWhileRunning(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // keep awake
        {
            using var k = new KeepAwake();
            k.Wanted = true;
            for (int i = 0; i < 40 && !k.Active; i++) await Task.Delay(50);
            bool on = k.Active;
            k.Wanted = false;
            for (int i = 0; i < 40 && k.Active; i++) await Task.Delay(50);
            test.Check("keep-awake: held while wanted, released after", on && !k.Active, $"on={on} after={k.Active}");

            var dir = test.Dir("awake");
            using var mgr = new DownloadManager(test.Cfg(dir), persist: false);
            var jb = mgr.Add(new DownloadRequest { Url = baseUrl + "/file?aw=1", OutputDir = dir, Connections = 1 });
            for (int i = 0; i < 60 && !mgr.KeepingAwake; i++) await Task.Delay(50);
            bool during = mgr.KeepingAwake;
            mgr.Pause(jb); await jb.Completion;
            for (int i = 0; i < 40 && mgr.KeepingAwake; i++) await Task.Delay(50);
            test.Check("keep-awake: manager holds the system awake only while a download runs", during && !mgr.KeepingAwake, $"during={during} after={mgr.KeepingAwake}");

            var dir2 = test.Dir("awake-off");
            var cfg2 = test.Cfg(dir2); cfg2.KeepAwake = false;
            using var mgr2 = new DownloadManager(cfg2, persist: false);
            var jb2 = mgr2.Add(new DownloadRequest { Url = baseUrl + "/file?aw=2", OutputDir = dir2, Connections = 1 });
            await Task.Delay(800);
            bool off = !mgr2.KeepingAwake;
            mgr2.Pause(jb2); await jb2.Completion;
            test.Check("keep-awake: the setting turns it off", off);
        }
    }

    [Group("manager: jobs.json saves, corrupt and locked lists")]
    static async Task ListFile(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // jobs.json: path learned during the download is saved at once, progress every 10 s, a corrupt file is kept
        {
            var dir = test.Dir("persist-live");
            using (var mgr = new DownloadManager(test.Cfg(dir), dir))
            {
                var jb = mgr.Add(new DownloadRequest { Url = baseUrl + "/file?pl=1&rate=1048576", OutputDir = dir, Connections = 1, FileName = "pl.bin" });
                var file = Path.Combine(dir, "jobs.json");
                string raw = "";
                for (int i = 0; i < 60; i++) { await Task.Delay(100); try { raw = File.ReadAllText(file); } catch { } if (raw.Contains("pl.bin")) break; }
                test.Check("jobs.json: the file path is saved while the job is still downloading", jb.State == JobState.Downloading && raw.Contains("pl.bin"), $"{jb.State}");
                long saved = 0;
                for (int i = 0; i < 160 && saved == 0; i++)
                {
                    await Task.Delay(100);
                    try { saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file)).RootElement[0].GetProperty("Downloaded").GetInt64(); } catch { }
                }
                test.Check("jobs.json: progress is saved periodically while downloading", saved > 0, $"downloaded in file={saved}");
                mgr.Pause(jb); await jb.Completion;
            }

            var dirX = test.Dir("corrupt-list");
            File.WriteAllText(Path.Combine(dirX, "jobs.json"), "{ this is not json");
            using (var m = new DownloadManager(test.Cfg(dirX), dirX))
            {
                test.Check("corrupt jobs.json is renamed, kept, and reported", m.Jobs.Count == 0 && m.CorruptListFile == Path.Combine(dirX, "jobs.json.corrupt")
                    && File.ReadAllText(Path.Combine(dirX, "jobs.json.corrupt")) == "{ this is not json" && !File.Exists(Path.Combine(dirX, "jobs.json")));
            }
            test.Check("after a corrupt list the next save writes a fresh jobs.json and leaves the kept file", File.ReadAllText(Path.Combine(dirX, "jobs.json")).Trim() == "[]" && File.Exists(Path.Combine(dirX, "jobs.json.corrupt")));
        }

        // jobs.json that is locked is never replaced by the empty list
        {
            var dirL = test.Dir("locked-list"); var jf = Path.Combine(dirL, "jobs.json");
            var good = System.Text.Json.JsonSerializer.Serialize(new List<JobRecord> { new() { Id = "keepme01", Request = new DownloadRequest { Url = "http://127.0.0.1:1/k.bin" }, State = JobState.Failed, CreatedUtc = DateTime.UtcNow } });
            File.WriteAllText(jf, good);
            string? msg; int count;
            using (var fs = new FileStream(jf, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                using var m = new DownloadManager(test.Cfg(dirL), dirL);
                m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/new.bin", OutputDir = dirL }, start: false);
                m.Save();
                msg = m.ListLoadError; count = m.Jobs.Count;
            }
            test.Check("locked jobs.json: reported, not renamed as corrupt, and left exactly as it was after saves",
                msg != null && count == 1 && File.ReadAllText(jf) == good && !File.Exists(jf + ".corrupt"), $"{msg} count={count}");

            var dirK = test.Dir("corrupt-stuck"); var kf = Path.Combine(dirK, "jobs.json");
            File.WriteAllText(kf, "{ not json"); File.WriteAllText(kf + ".corrupt", "older");
            using (var hold = new FileStream(kf + ".corrupt", FileMode.Open, FileAccess.Read, FileShare.None))
            {
                using var m = new DownloadManager(test.Cfg(dirK), dirK);
                m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/new.bin", OutputDir = dirK }, start: false);
                m.Save();
                msg = m.ListLoadError;
            }
            test.Check("corrupt jobs.json that cannot be set aside is not overwritten", msg != null && File.ReadAllText(kf) == "{ not json", $"{msg}");
        }
    }

    [Group("manager: keep awake after racing starts and pauses")]
    static async Task AwakeRace(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // many threads starting and pausing jobs: when everything has stopped the system is no longer held awake
        {
            var dir = test.Dir("awake-race");
            using var m = new DownloadManager(test.Cfg(dir), persist: false);
            Parallel.For(0, 48, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
            {
                var j = m.Add(new DownloadRequest { Url = baseUrl + "/file?mb=2&rate=262144&aw=h" + i, OutputDir = dir, Connections = 1, FileName = "h" + i + ".bin" });
                Thread.Sleep(Random.Shared.Next(0, 25));
                m.Pause(j);
            });
            await Until(() => m.Jobs.All(j => j.State is JobState.Paused or JobState.Failed or JobState.Completed), 20000);
            await Task.WhenAll(m.Jobs.Select(j => j.Completion));
            bool off = await Until(() => !m.KeepingAwake, 3000);
            test.Check("keep-awake: not held after threads started and paused many jobs at once", off, $"awake={m.KeepingAwake}");
        }
    }

    [Group("manager: job events and the watcher's list reads happen outside locks")]
    static async Task OutsideLocks(TestContext test)
    {
        // each listener checks, while it is being called, that another thread can take the other side's lock;
        // one that cannot within 2 s means the two locks are taken in opposite orders and can deadlock
        static bool Free(Action other) => Task.Run(other).Wait(2000);

        // the manager raises a job's change after leaving its lock, so a listener's other thread can read Jobs
        {
            using var m = new DownloadManager(test.Cfg(test.Dir("locks-add")), persist: false);
            bool? jobsFree = null;
            m.JobChanged += j => { if (jobsFree == null && j.State == JobState.Paused) jobsFree = Free(() => _ = m.Jobs); };
            m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/locks.bin" }, start: false);
            test.Check("manager: adding a paused job raises its change outside the manager's lock", jobsFree == true, $"{jobsFree}");
        }

        // the watcher reads the job list before taking its own lock, so the list's owner may call into the watcher meanwhile
        {
            var j = new DownloadJob(new DownloadRequest { Url = "http://x/locks", BatchId = "LB", BatchName = "locks" }, new AppConfig());
            JobWatcher w = null!;
            var reads = new List<bool>();
            w = new JobWatcher(() => { reads.Add(Free(() => _ = w.Pending)); return new[] { j }; });
            j.SetState(JobState.Downloading); w.JobChanged(j);
            j.SetState(JobState.Completed); w.JobChanged(j); // the last link of a batch ended: the batch's links are read
            w.Arm(AfterDoneAction.Exit); w.Tick();
            test.Check("watcher: the job list is read outside the watcher's lock (batch end and tick)", reads.Count == 2 && reads.All(r => r), string.Join(",", reads));
        }
    }

    [Group("manager: job lifecycle and relinking")]
    static async Task Lifecycle(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // job lifecycle: the manager owns each run's cancellation and applies how it ended; a fresh link goes through one checked step
        {
            DownloadManager Fake(string name, Func<DownloadJob, CancellationToken, Task<RunEnd>> run) { var m = new DownloadManager(test.Cfg(test.Dir(name)), persist: false); m.RunJob = run; return m; }
            static async Task<RunEnd> Hold(CancellationToken ct, int drainMs = 0)
            {
                try { await Task.Delay(10_000, ct); return new(JobState.Completed); }
                catch (OperationCanceledException) { if (drainMs > 0) await Task.Delay(drainMs); return new(JobState.Paused); } // a real run flushes its checkpoint first
            }
            var unauthorized = JobFailure.From(new HttpRequestException("HTTP 401", null, System.Net.HttpStatusCode.Unauthorized));

            // a pause that comes right after the run was started reaches it
            using (var m = Fake("life-pause", (j, ct) => Hold(ct)))
            {
                int lost = 0;
                for (int i = 0; i < 200; i++)
                {
                    var j = m.Add(new DownloadRequest { Url = $"http://127.0.0.1:1/p{i}.bin" });
                    m.Pause(j); await j.Completion;
                    if (j.State != JobState.Paused) lost++;
                }
                test.Check("lifecycle: a pause right after add always stops the run (200 tries)", lost == 0, $"{lost} lost");
            }
            {
                var dir = test.Dir("life-pause-real");
                using var m = new DownloadManager(test.Cfg(dir), persist: false);
                int lost = 0;
                for (int i = 0; i < 30; i++)
                {
                    var j = m.Add(new DownloadRequest { Url = baseUrl + $"/file?mb=2&lp={i}", OutputDir = dir });
                    m.Pause(j); await j.Completion;
                    if (j.State != JobState.Paused) lost++;
                }
                test.Check("lifecycle: a pause right after add stops a real run before it fetches anything (30 tries)", lost == 0, $"{lost} lost");
            }

            // a resume while a pause is still ending the run starts it again; a pause after that resume wins
            {
                int starts = 0;
                using var m = Fake("life-resume", (j, ct) => { Interlocked.Increment(ref starts); return Hold(ct, drainMs: 300); });
                var j = m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/r.bin" });
                await Until(() => Volatile.Read(ref starts) == 1);
                m.Pause(j); m.Resume(j);
                await j.Completion;
                bool again = await Until(() => Volatile.Read(ref starts) == 2, 3000);
                test.Check("lifecycle: a resume while a pause is still ending the run starts it again once it has ended", again && j.State == JobState.Queued, $"starts={starts} {j.State}");
                m.Pause(j); m.Resume(j); m.Pause(j);
                await j.Completion; await Task.Delay(100);
                test.Check("lifecycle: a pause after such a resume wins", starts == 2 && j.State == JobState.Paused, $"starts={starts} {j.State}");
            }

            // re-adding a URL carries the fresh login and user agent into the existing job
            {
                var dir = test.Dir("life-readd");
                using var m = new DownloadManager(test.Cfg(dir), persist: false);
                var url = baseUrl + "/auth/file?readd=1";
                var j = m.Add(new DownloadRequest { Url = url, OutputDir = dir, Cookie = "c=1" });
                await j.Completion;
                var again = new DownloadRequest { Url = url, OutputDir = dir, UserAgent = "EDM-Test/2" };
                again.Headers["Authorization"] = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:p@ss"));
                var same = m.Add(again);
                await same.Completion;
                test.Check("relink: re-adding a URL that failed with 401 merges the new Authorization header and user agent into that job, which completes",
                    ReferenceEquals(same, j) && m.Jobs.Count == 1 && j.State == JobState.Completed && j.Request.UserAgent == "EDM-Test/2" && j.Request.Cookie == "c=1" && Verify(j.FilePath, 2 * 1024 * 1024),
                    $"{j.State} {j.Error} jobs={m.Jobs.Count} ua={j.Request.UserAgent}");
            }

            // the login dialog: a fresh link with one header, refused while the job runs, applied once it failed
            {
                var gate = new TaskCompletionSource<RunEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
                int runs = 0;
                using var m = Fake("life-login", (j, ct) => { Interlocked.Increment(ref runs); return gate.Task; });
                var j = m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/login.bin", Cookie = "c=1" });
                var login = new DownloadRequest { Url = j.Url }; login.Headers["Authorization"] = "Basic eA==";
                bool whileRunning = m.Relink(j, login, RelinkKind.Refresh);
                test.Check("relink: a login for a running job is refused and the running request is untouched", !whileRunning && !j.Request.Headers.ContainsKey("Authorization"), $"{whileRunning}");
                gate.SetResult(new(JobState.Failed, unauthorized));
                await j.Completion;
                gate = new(TaskCreationOptions.RunContinuationsAsynchronously); gate.SetResult(new(JobState.Completed));
                bool applied = m.Relink(j, login, RelinkKind.Refresh);
                await j.Completion;
                test.Check("relink: a login for the failed job adds the header, keeps the cookie, and runs it again",
                    applied && runs == 2 && j.State == JobState.Completed && j.Request.Headers["Authorization"] == "Basic eA==" && j.Request.Cookie == "c=1" && j.Failure == null,
                    $"{applied} runs={runs} {j.State}");
                bool onDone = m.Relink(j, new DownloadRequest { Url = "http://127.0.0.1:1/elsewhere.bin" }, RelinkKind.Refresh);
                test.Check("relink: a completed job is never rewritten", !onDone && j.Url == "http://127.0.0.1:1/login.bin", j.Url);
                bool sameOnPlain = m.Relink(j, login, RelinkKind.SameFile);
                test.Check("relink: the same-file kind is refused for a job that awaits no decision", !sameOnPlain);
            }

            // the "refresh" command: carries the headers, and is refused for a completed job
            using (var m = Fake("life-refresh", (j, ct) => Task.FromResult(j.Url.Contains("/old") ? new RunEnd(JobState.Failed, new JobFailure(FailureKind.Other, "expired")) : new RunEnd(JobState.Completed))))
            {
                var ipc = new IpcServer(m);
                var f = m.Add(new DownloadRequest { Url = "http://127.0.0.1:1/old.bin", Cookie = "c=1" });
                await f.Completion;
                var fresh = new DownloadRequest { Url = "http://127.0.0.1:1/new.bin" }; fresh.Headers["Authorization"] = "Bearer t";
                var o = Protocol.AddRequest(fresh); o["cmd"] = "refresh"; o["id"] = f.Id; o["userAgent"] = "UA/3";
                var r1 = await ipc.RespondAsync(o.ToJsonString());
                await f.Completion;
                test.Check("refresh: a failed job takes the new URL, user agent and headers, keeps its cookie, and runs again",
                    (bool?)r1["ok"] == true && f.State == JobState.Completed && f.Url == "http://127.0.0.1:1/new.bin" && f.Request.UserAgent == "UA/3" && f.Request.Headers["Authorization"] == "Bearer t" && f.Request.Cookie == "c=1",
                    $"{r1.ToJsonString()} {f.State} {f.Url}");
                var o2 = Protocol.Request("refresh", f.Id); o2["url"] = "http://127.0.0.1:1/third.bin";
                var r2 = await ipc.RespondAsync(o2.ToJsonString());
                test.Check("refresh: a completed job keeps its URL and the reply says the link was not changed", (bool?)r2["ok"] == false && f.Url == "http://127.0.0.1:1/new.bin", r2.ToJsonString());
            }

            // a browser link for a failed job that starts while the link is checked: the job keeps its link and the reply names a new job
            {
                var dir = test.Dir("life-race"); var data = test.Dir("life-race-data");
                var oldUrl = baseUrl + "/file?race=old";
                var rec = new JobRecord { Id = "race0001", Request = new DownloadRequest { Url = oldUrl, OutputDir = dir, FileName = "race.bin" }, State = JobState.Failed, FilePath = Path.Combine(dir, "race.bin"), Total = Size, Failure = new JobFailure(FailureKind.SourceChanged, "web page") { Problem = SourceProblem.WebPage }, CreatedUtc = DateTime.UtcNow };
                File.WriteAllText(Path.Combine(data, "jobs.json"), System.Text.Json.JsonSerializer.Serialize(new List<JobRecord> { rec }));
                using var m = new DownloadManager(test.Cfg(dir), data);
                var gate = new TaskCompletionSource<RunEnd>(TaskCreationOptions.RunContinuationsAsynchronously);
                m.RunJob = (j, ct) => gate.Task;
                var job = m.Find("race0001")!;
                var adding = m.AddRelinkingAsync(new DownloadRequest { Url = baseUrl + "/file?race=new&holdMs=1500", OutputDir = dir, FileName = "race.bin" }, start: false);
                await Task.Delay(300);
                m.Resume(job); // the job starts while its check waits for the server
                var got = await adding;
                test.Check("relink add: a job that started during the check keeps its link, and the link becomes a new job",
                    !ReferenceEquals(got, job) && job.Url == oldUrl && m.Jobs.Count == 2 && got.Url.Contains("race=new"), $"{got.Id} {job.Url} jobs={m.Jobs.Count}");
                gate.SetResult(new(JobState.Paused));
                await job.Completion;
            }
        }
    }
}
