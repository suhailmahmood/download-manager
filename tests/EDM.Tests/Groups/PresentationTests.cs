/// <summary>UI-free view rules: job text, the download list, theme, job activity and the job watcher.</summary>
static class PresentationTests
{
    [Group("presentation: job text")]
    static async Task Texts(TestContext test)
    {
        // JobText: one size, speed, ETA and status text for every view
        {
            const long MB = 1L << 20, GB = 1L << 30;
            test.Check("size: 0, 1023 and 1024 bytes", JobText.Size(0) == "0 B" && JobText.Size(1023) == "1023 B" && JobText.Size(1024) == "1 KB", $"{JobText.Size(0)} | {JobText.Size(1023)} | {JobText.Size(1024)}");
            test.Check("size: KB whole, MB up to one decimal, GB up to two, trailing zeros dropped", JobText.Size(1536) == "2 KB" && JobText.Size(MB) == "1 MB" && JobText.Size(MB + MB / 2) == "1.5 MB" && JobText.Size(GB) == "1 GB" && JobText.Size(GB + GB / 4) == "1.25 GB",
                $"{JobText.Size(1536)} | {JobText.Size(MB + MB / 2)} | {JobText.Size(GB + GB / 4)}");
            test.Check("size: negative reads as 0 B", JobText.Size(-5) == "0 B");
            test.Check("speed: unit per second, never negative", JobText.Speed(0) == "0 B/s" && JobText.Speed(2.5 * MB) == "2.5 MB/s" && JobText.Speed(-3) == "0 B/s", $"{JobText.Speed(2.5 * MB)}");
            test.Check("progress: with and without a known total", JobText.Progress(MB, 4 * MB) == "1 MB of 4 MB" && JobText.Progress(MB, 0) == "1 MB");
            test.Check("eta: unknown total or no speed gives nothing", JobText.Eta(0, 0, 1000) == "" && JobText.Eta(0, 100, 0) == "" && JobText.Eta(0, 100, 1) == "");
            test.Check("eta: seconds, minutes, hours", JobText.Eta(0, 100, 10) == "10s" && JobText.Eta(0, 90 * 10, 10) == "1m 30s" && JobText.Eta(0, 3700 * 10, 10) == "1h 1m" && JobText.Eta(0, 105, 10) == "11s",
                $"{JobText.Eta(0, 100, 10)} | {JobText.Eta(0, 900, 10)} | {JobText.Eta(0, 37000, 10)}");
            test.Check("percent: unknown shows ?", JobText.Percent(0.426) == "43%" && JobText.Percent(-1) == "?");

            var st = new[]
            {
                (JobState.Queued, "Queued"), (JobState.Probing, "Connecting…"), (JobState.Finalizing, "Processing…"), (JobState.Failed, "Failed"),
            };
            test.Check("status: states without progress text", st.All(x => JobText.Status(x.Item1, 0.5, false, false) == x.Item2));
            test.Check("status: downloading shows percent, unknown shows Downloading, live shows recording",
                JobText.Status(JobState.Downloading, 0.5, false, false) == "50%" && JobText.Status(JobState.Downloading, -1, false, false) == "Downloading" && JobText.Status(JobState.Downloading, -1, true, false) == "Recording live stream");
            test.Check("status: paused keeps the percent", JobText.Status(JobState.Paused, 0.25, false, false) == "Paused · 25%" && JobText.Status(JobState.Paused, -1, false, false) == "Paused");
            test.Check("status: completed flags an unverified size", JobText.Status(JobState.Completed, 1, false, false) == "Completed" && JobText.Status(JobState.Completed, 1, false, true) == "Completed · may be incomplete");
            test.Check("detail: failed shows the error, a failure without one shows the sizes",
                JobText.Detail(JobState.Failed, MB, 4 * MB, 0, 0, "boom") == "boom" && JobText.Detail(JobState.Failed, MB, 4 * MB, 0, 0, null) == "1 MB of 4 MB");
            test.Check("detail: downloading adds speed, time left and connections",
                JobText.Detail(JobState.Downloading, MB, 11 * MB, MB, 1, null) == "1 MB of 11 MB  ·  1 MB/s  ·  10s left  ·  1 connection" && JobText.Detail(JobState.Downloading, MB, 0, 0, 4, null) == "1 MB  ·  4 connections");
            test.Check("detail: paused and queued show only the sizes", JobText.Detail(JobState.Paused, MB, 4 * MB, 99, 3, null) == "1 MB of 4 MB" && JobText.Detail(JobState.Queued, 0, 0, 0, 0, null) == "");

            var inv = System.Globalization.CultureInfo.InvariantCulture;
            var added = new DateTime(2025, 3, 5, 14, 7, 0, DateTimeKind.Local).ToUniversalTime();
            test.Check("stamp: local time, no year within the current year", JobText.Stamp(added, new DateTime(2025, 12, 31), inv) == "Mar 5, 2:07 PM", JobText.Stamp(added, new DateTime(2025, 12, 31), inv));
            test.Check("stamp: the year shows for another year", JobText.Stamp(added, new DateTime(2026, 1, 1), inv) == "Mar 5, 2025, 2:07 PM", JobText.Stamp(added, new DateTime(2026, 1, 1), inv));
            test.Check("glyph: by extension, any case", JobText.Glyph("clip.MP4") == "\uE714" && JobText.Glyph("song.flac") == "\uE8D6" && JobText.Glyph("a.tar.gz") == "\uF012"
                && JobText.Glyph("setup.exe") == "\uE756" && JobText.Glyph("photo.jpeg") == "\uEB9F" && JobText.Glyph("notes.txt") == "\uE8A5");
            test.Check("glyph: unknown or no extension gets the document icon", JobText.Glyph("data.bin") == "\uE8A5" && JobText.Glyph("README") == "\uE8A5" && JobText.Glyph("") == "\uE8A5");
        }
    }

    [Group("presentation: download list")]
    static async Task ListModel(TestContext test)
    {
        // download list model: filter, batch, search, order, counts, batch labels and bulk scope
        {
            var cfg = new AppConfig();
            var t0 = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            DownloadJob J(string url, JobState st, int minute, string? batch = null, string? file = null)
            {
                var j = new DownloadJob(new DownloadRequest { Url = url, BatchId = batch, FileName = file }, cfg);
                j.CreatedUtc = t0.AddMinutes(minute);
                if (st != JobState.Queued) j.SetState(st);
                return j;
            }
            var a = J("http://h/alpha.zip", JobState.Completed, 1);
            var b = J("http://h/beta.zip", JobState.Paused, 2, "B1");
            var c = J("http://h/gamma.zip", JobState.Downloading, 3, "B1");
            var d = J("http://other/x?q=1", JobState.Failed, 4, null, "Delta.iso");
            var e = J("http://h/eps.zip", JobState.Completed, 5, "B1");
            var jobs = new[] { a, b, c, d, e };
            var rows = JobRow.Of(jobs);
            var l = new DownloadList();
            string Names(IEnumerable<IListRow> r) => string.Join(",", r.Select(x => x.Name));
            test.Check("list: newest first by default, every state", Names(l.Rows(rows)) == "eps.zip,Delta.iso,gamma.zip,beta.zip,alpha.zip", Names(l.Rows(rows)));
            l.Sort = "oldest";
            test.Check("list: oldest first", Names(l.Rows(rows)) == "alpha.zip,beta.zip,gamma.zip,Delta.iso,eps.zip");
            l.Sort = "name";
            test.Check("list: name order", Names(l.Rows(rows)) == "alpha.zip,beta.zip,Delta.iso,eps.zip,gamma.zip", Names(l.Rows(rows)));
            l.Sort = "newest";
            l.Filter = ListFilter.Active;
            test.Check("list: Active filter", Names(l.Rows(rows)) == "gamma.zip");
            l.Filter = ListFilter.Stopped;
            test.Check("list: Paused / failed filter", Names(l.Rows(rows)) == "Delta.iso,beta.zip");
            l.Filter = ListFilter.Done;
            e.CompletedUtc = t0.AddMinutes(10); a.CompletedUtc = t0.AddMinutes(20);
            test.Check("list: Completed filter orders by when it finished", Names(l.Rows(rows)) == "alpha.zip,eps.zip", Names(l.Rows(rows)));
            l.Filter = ListFilter.All; l.Query = "  DELTA ";
            test.Check("list: search matches the name, ignoring case and spaces around", Names(l.Rows(rows)) == "Delta.iso");
            l.Query = "other/x";
            test.Check("list: search matches the URL", Names(l.Rows(rows)) == "Delta.iso");
            l.Query = "";
            l.BatchId = "B1";
            test.Check("list: a picked batch shows only its downloads", Names(l.Rows(rows)) == "eps.zip,gamma.zip,beta.zip");
            var counts = l.Count(jobs);
            test.Check("list: counts follow the picked batch", counts is { All: 3, Active: 1, Done: 1, Stopped: 1 }, counts.ToString());
            l.Filter = ListFilter.Stopped;
            test.Check("list: the window's bulk scope is what shows", l.Shown(rows).SequenceEqual(new[] { b }));
            test.Check("list: the tray's scope is the picked batch, whatever the filter", l.BatchScope(jobs).SequenceEqual(new[] { b, c, e }));
            test.Check("list: clicking the lit filter with the batch picker shown goes back to all", l.Pick(ListFilter.Stopped, true) == ListFilter.All
                && l.Pick(ListFilter.Stopped, false) == ListFilter.Stopped && l.Pick(ListFilter.Done, true) == ListFilter.Done);
            var history = new List<BatchEntry> { new() { Id = "B0", Name = "Old", Count = 4 }, new() { Id = "B1", Name = "Pics", Count = 3 } };
            var choices = l.Batches(jobs, history);
            test.Check("list: batch picker labels, newest batch first, cleared batch marked",
                string.Join("|", choices.Select(x => x.Label)) == "All downloads · 5|Pics (1/3 done)|Old (cleared)" && choices[1].Id == "B1" && choices[0].Id == null,
                string.Join("|", choices.Select(x => x.Label)));
            test.Check("list: tray suffix names the picked batch", l.BatchSuffix(history) == " (Pics)");
            l.Batches(jobs, history.Take(1).ToList());
            test.Check("list: a picked batch no longer on record is dropped", l.BatchId == null && l.BatchSuffix(history) == "");
            cfg.SpeedLimitKBps = 100; cfg.Connections = 8;
            test.Check("list: status line", DownloadList.Status(new ListCounts(3, 0, 0, 0, 0), cfg) == "Idle  ·  limit 100 KB/s  ·  8 connections per download"
                && DownloadList.Status(new ListCounts(3, 2, 0, 0, 2 * 1024 * 1024), cfg).StartsWith("2 active  ·  2 MB/s"));
            test.Check("list: empty text tells no downloads from no match", DownloadList.EmptyText(false).Title == "No downloads yet" && DownloadList.EmptyText(true).Title == "Nothing here");
        }
    }

    [Group("presentation: theme")]
    static async Task ThemeRules(TestContext test)
    {
        // theme rules: light/dark choice, tint, plain color and accent from settings + Windows facts
        {
            var sysAccent = new Rgb(0x00, 0x78, 0xD4);
            ResolvedTheme T(bool? forced, bool opaque, string hex, int opacity, bool sysDark = true) =>
                ThemeResolver.Resolve(new(forced, opaque, hex, opacity, sysDark, sysAccent));

            test.Check("hex parse: #RRGGBB, #RGB, #AARRGGBB, junk", Rgb.ParseHex("#1B1F2A") == new Rgb(0x1B, 0x1F, 0x2A) && Rgb.ParseHex("#fff") == new Rgb(255, 255, 255)
                && Rgb.ParseHex("#80102030") == new Rgb(0x10, 0x20, 0x30) && Rgb.ParseHex("nope") == null && Rgb.ParseHex("") == null);
            test.Check("Auto follows Windows for see-through materials", T(null, false, "#1B1F2A", 35, sysDark: true).Dark && !T(null, false, "#1B1F2A", 35, sysDark: false).Dark);
            test.Check("explicit Light and Dark beat Windows", !T(false, false, "#1B1F2A", 35, true).Dark && T(true, false, "#1B1F2A", 35, false).Dark);
            test.Check("opaque + Auto: a pale tint at full strength flips to light even on a dark system", !T(null, true, "#FFFFFF", 100, sysDark: true).Dark);
            test.Check("opaque + Auto: a dark tint at full strength flips to dark on a light system", T(null, true, "#101010", 100, sysDark: false).Dark);
            test.Check("opaque + explicit Dark obeyed even for a pale tint", T(true, true, "#FFFFFF", 100, sysDark: false).Dark);
            test.Check("luminance threshold: 139 dark, 140 not", ThemeResolver.IsDark(new Rgb(139, 139, 139)) && !ThemeResolver.IsDark(new Rgb(140, 140, 140)));
            var p0 = T(true, true, "#FF0000", 0); var p100 = T(true, true, "#FF0000", 100); var p50 = T(false, true, "#000000", 50);
            test.Check("plain color: 0% is the system gray, 100% the tint", p0.Plain == ThemeResolver.PlainDark && p100.Plain == new Rgb(255, 0, 0)
                && T(false, true, "#FF0000", 0).Plain == ThemeResolver.PlainLight && p50.Plain == new Rgb(122, 122, 122));
            test.Check("tint alpha = strength up to the knee (20% = Files' #32); clamped", T(null, false, "#112233", 10).TintAlpha == 26 && T(null, false, "#112233", 20).TintAlpha == 51
                && T(null, false, "#112233", 60).TintAlpha == 89
                && T(null, false, "#112233", -5).TintAlpha == 0);
            test.Check("tint alpha at full strength leaves the material visible", T(null, false, "#112233", 100).TintAlpha == (byte)Math.Round(ThemeResolver.MaxTintAlpha * 255)
                && T(null, false, "#112233", 500).TintAlpha == T(null, false, "#112233", 100).TintAlpha);
            test.Check("tint alpha rises with every step", Enumerable.Range(0, 100).All(n => ThemeResolver.TintAlpha((n + 1) / 100.0) > ThemeResolver.TintAlpha(n / 100.0)));
            test.Check("empty tint uses the Windows accent", T(null, false, "", 50).Tint == sysAccent && T(null, false, "  ", 50).Tint == sysAccent);
            test.Check("unparsable tint falls back to the default tint", T(null, false, "zzz", 50).Tint == ThemeResolver.DefaultTint);
            test.Check("empty tint: accent comes from Windows shades", T(null, false, "", 50).AccentFromSystem);
            test.Check("gray tint (no hue) gets the Windows shades", T(null, false, "#808080", 50).AccentFromSystem && T(null, false, "#1B1F2A", 50).AccentFromSystem == (ThemeResolver.Hsl(new Rgb(0x1B, 0x1F, 0x2A)).S < ThemeResolver.MinAccentSaturation));
            var red = T(true, false, "#FF0000", 50); var redLight = T(false, false, "#FF0000", 50);
            var (rh, rs, rl) = ThemeResolver.Hsl(red.Accent); var (_, _, ll) = ThemeResolver.Hsl(redLight.Accent);
            test.Check("colored tint: accent keeps the hue, muted", !red.AccentFromSystem && Math.Abs(rh) < 1 && rs <= ThemeResolver.AccentMaxSaturation + 0.02);
            var white = new Rgb(255, 255, 255);
            test.Check("accent sits at the theme's luminance and carries white text", Math.Abs(ThemeResolver.Luminance(red.Accent) - ThemeResolver.AccentLumDark) < 0.01
                && Math.Abs(ThemeResolver.Luminance(redLight.Accent) - ThemeResolver.AccentLumLight) < 0.01
                && Wcag.Contrast(red.Accent, white) >= 4 && Wcag.Contrast(redLight.Accent, white) >= 4.5);
            test.Check("yellow tint gets a deep, not neon, accent", Wcag.Contrast(T(true, false, "#FFB900", 20).Accent, white) >= 4);
            test.Check("accent hover is lighter on dark, darker on light", ThemeResolver.Hsl(red.AccentHover).L > rl && ThemeResolver.Hsl(redLight.AccentHover).L < ll);
            // the Windows blue accent's shades: Dark1 and Dark2 on a light UI, Light2 and Light3 on a dark one
            Rgb blueDark1 = new(0x00, 0x5A, 0x9E), blueDark2 = new(0x00, 0x42, 0x75), blueLight2 = new(0x99, 0xEB, 0xFF), blueLight3 = new(0xCC, 0xF5, 0xFF);
            test.Check("text on the accent: white on derived accents and dark Windows shades, black on light ones",
                ThemeResolver.OnAccent(red.Accent, red.AccentHover) == white && ThemeResolver.OnAccent(redLight.Accent, redLight.AccentHover) == white
                && ThemeResolver.OnAccent(blueDark1, blueDark2) == white && ThemeResolver.OnAccent(blueLight2, blueLight3) == ThemeResolver.Black);
            test.Check("text on the accent: a hover shade too light for white makes it black", ThemeResolver.OnAccent(blueDark1, blueLight3) == ThemeResolver.Black);
            test.Check("HSV: primaries and gray", new Rgb(255, 0, 0).ToHsv() == (0, 1, 1) && new Rgb(0, 0, 255).ToHsv() == (240, 1, 1) && new Rgb(128, 128, 128).ToHsv().S == 0
                && Rgb.FromHsv(120, 1, 1) == new Rgb(0, 255, 0) && Rgb.FromHsv(0, 0, 0) == new Rgb(0, 0, 0));
            var hsvMiss = new List<Rgb>();
            for (int r = 0; r < 256; r += 15) for (int g = 0; g < 256; g += 15) for (int b = 0; b < 256; b += 15)
                {
                    var c = new Rgb((byte)r, (byte)g, (byte)b); var (h, sv, v) = c.ToHsv();
                    if (Rgb.FromHsv(h, sv, v) != c || h is < 0 or >= 360) hsvMiss.Add(c);
                }
            test.Check("HSV round trip", hsvMiss.Count == 0, string.Join(", ", hsvMiss.Take(5)));
            test.Check("HSL round trip", ThemeResolver.FromHsl(ThemeResolver.Hsl(new Rgb(30, 144, 255)).H, ThemeResolver.Hsl(new Rgb(30, 144, 255)).S, ThemeResolver.Hsl(new Rgb(30, 144, 255)).L) == new Rgb(30, 144, 255));
        }
    }

    [Group("presentation: job activity")]
    static async Task Activity(TestContext test)
    {
        // job activity: state groupings and the batch scope
        {
            string Names(Func<JobState, bool> f) => string.Join(",", Enum.GetValues<JobState>().Where(f));
            test.Check("activity: IsActive = Queued, Probing, Downloading, Finalizing", Names(s => s.IsActive()) == "Queued,Probing,Downloading,Finalizing", Names(s => s.IsActive()));
            test.Check("activity: CanPause = IsActive without Finalizing", Names(s => s.CanPause()) == "Queued,Probing,Downloading", Names(s => s.CanPause()));
            test.Check("activity: CanResume = IsStopped = Paused, Failed", Names(s => s.CanResume()) == "Failed,Paused" || Names(s => s.CanResume()) == "Paused,Failed", Names(s => s.CanResume()));
            test.Check("activity: IsStopped matches CanResume", Enum.GetValues<JobState>().All(s => s.IsStopped() == s.CanResume()));
            test.Check("activity: IsFinished = Completed, Failed", Names(s => s.IsFinished()) == "Completed,Failed", Names(s => s.IsFinished()));
            test.Check("activity: every state is exactly one of active, stopped, completed", Enum.GetValues<JobState>().All(s => (s.IsActive() ? 1 : 0) + (s.IsStopped() ? 1 : 0) + (s == JobState.Completed ? 1 : 0) == 1));

            DownloadJob Mk(string? batch = null, string? name = null) =>
                new(new DownloadRequest { Url = "http://x/" + Guid.NewGuid().ToString("N")[..6], BatchId = batch, BatchName = name }, new AppConfig());
            var a1 = Mk("A"); var a2 = Mk("A"); var b1 = Mk("B"); var solo = Mk();
            var all4 = new List<DownloadJob> { a1, a2, b1, solo };
            test.Check("batch scope: null picks every job", all4.InBatch(null).Count() == 4);
            test.Check("batch scope: a batch id picks only its jobs", all4.InBatch("A").SequenceEqual(new[] { a1, a2 }) && all4.InBatch("B").SequenceEqual(new[] { b1 }));
            test.Check("batch scope: a job without a batch is in no picked batch", !solo.InBatch("A") && solo.InBatch(null));
            test.Check("batch scope: an unknown batch picks nothing", !all4.InBatch("Z").Any());
        }
    }

    [Group("presentation: job watcher")]
    static async Task WatcherNotices(TestContext test)
    {
        // job watcher: completion, batch and login notices, and the "when all done" rule
        {
            var jobs = new List<DownloadJob>();
            DownloadJob Mk(string? batch = null, string? name = null)
            {
                var j = new DownloadJob(new DownloadRequest { Url = "http://x/" + Guid.NewGuid().ToString("N")[..6], BatchId = batch, BatchName = name }, new AppConfig());
                jobs.Add(j); return j;
            }
            void Move(JobWatcher w, DownloadJob j, JobState s, string? error = null, string? file = null, JobFailure? failure = null)
            {
                if (error != null || file != null || failure != null) { j.Restore(new JobRecord { Id = j.Id, Request = j.Request, State = s, FilePath = file, Failure = failure ?? (error != null ? new JobFailure(FailureKind.Other, error) : null) }); j.Notify(); }
                else j.SetState(s);
                w.JobChanged(j);
            }
            JobWatcher Watch(out List<string> log, out List<BatchFinished> batches)
            {
                jobs.Clear();
                var w = new JobWatcher(() => jobs.ToArray());
                var l = log = new List<string>(); var bl = batches = new List<BatchFinished>();
                w.JobCompleted += e => l.Add("done " + e.Job.Id);
                w.JobFailed += e => l.Add("failed " + e.Job.Id + " " + e.Error);
                w.BatchFinished += e => { l.Add("batch " + e.Summary); bl.Add(e); };
                w.LoginNeeded += e => l.Add("login " + e.Job.Id);
                w.AllDone += e => l.Add("alldone " + e.Action);
                w.AllDoneCanceled += () => l.Add("allcanceled");
                return w;
            }
            void RunAll(JobWatcher w, params DownloadJob[] js) { foreach (var j in js) { Move(w, j, JobState.Queued); Move(w, j, JobState.Downloading); } }

            // single downloads
            {
                var w = Watch(out var log, out _);
                var j = Mk(); var f = Mk();
                RunAll(w, j, f);
                Move(w, j, JobState.Finalizing); Move(w, j, JobState.Completed, file: Path.Combine(test.Root, "one.bin"));
                Move(w, f, JobState.Failed, error: "HTTP 500");
                test.Check("watcher: a single download reports completion and failure with reason, nothing while running", string.Join("|", log) == $"done {j.Id}|failed {f.Id} HTTP 500", string.Join("|", log));
                w.JobChanged(j); w.JobChanged(f);
                test.Check("watcher: repeating a change without a state change reports nothing", log.Count == 2);
                var quiet = Mk(); Move(w, quiet, JobState.Failed);
                test.Check("watcher: a failure without a reason is not reported", log.Count == 2);
            }

            // batch of three
            {
                var w = Watch(out var log, out var bl);
                var x = new[] { Mk("B1", "Pics"), Mk("B1", "Pics"), Mk("B1", "Pics") };
                RunAll(w, x);
                Move(w, x[0], JobState.Completed, file: Path.Combine(test.Root, "a.bin"));
                Move(w, x[1], JobState.Completed, file: Path.Combine(test.Root, "b.bin"));
                test.Check("watcher: a batch is not reported while a link is still running", log.Count == 0);
                Move(w, x[2], JobState.Completed, file: Path.Combine(test.Root, "c.bin"));
                test.Check("watcher: 3-link batch reports once, with summary and the three files", log.Count == 1 && bl[0].Summary == "Pics: 3 completed" && bl[0].Jobs.Count == 3, string.Join("|", log));
                w.JobChanged(x[2]);
                test.Check("watcher: batch links are never reported singly", log.Count == 1);
            }

            // a failed link is part of the summary
            {
                var w = Watch(out var log, out var bl);
                var x = new[] { Mk("B2", "Mix"), Mk("B2", "Mix"), Mk("B2", "Mix") };
                RunAll(w, x);
                Move(w, x[0], JobState.Completed, file: Path.Combine(test.Root, "a.bin"));
                Move(w, x[1], JobState.Failed, error: "HTTP 404");
                Move(w, x[2], JobState.Completed, file: Path.Combine(test.Root, "c.bin"));
                test.Check("watcher: a failed link is counted in the batch summary and left out of the files", log.Count == 1 && bl[0].Summary == "Mix: 2 completed, 1 failed" && bl[0].Failed == 1 && bl[0].Jobs.Count == 2, string.Join("|", log));
            }

            // pause holds the batch, resume re-arms it
            {
                var w = Watch(out var log, out var bl);
                var x = new[] { Mk("B3", "P"), Mk("B3", "P") };
                RunAll(w, x);
                Move(w, x[0], JobState.Completed, file: Path.Combine(test.Root, "a.bin"));
                Move(w, x[1], JobState.Paused);
                test.Check("watcher: a paused link holds the batch notice back", log.Count == 0);
                Move(w, x[1], JobState.Queued); Move(w, x[1], JobState.Downloading);
                Move(w, x[1], JobState.Completed, file: Path.Combine(test.Root, "b.bin"));
                test.Check("watcher: pause then resume then finish reports the batch once", log.Count == 1 && bl[0].Summary == "P: 2 completed", string.Join("|", log));
                Move(w, x[1], JobState.Queued); Move(w, x[1], JobState.Downloading);
                Move(w, x[1], JobState.Completed, file: Path.Combine(test.Root, "b.bin"));
                test.Check("watcher: a link resumed after the report re-arms the batch, reported again when it ends", log.Count == 2);
            }

            // login
            {
                var w = Watch(out var log, out _);
                var j = Mk(); var k = Mk("B4", "L");
                var unauthorized = JobFailure.From(new HttpRequestException("HTTP 401", null, System.Net.HttpStatusCode.Unauthorized));
                RunAll(w, j, k);
                Move(w, j, JobState.Failed, failure: unauthorized);
                w.JobChanged(j);
                test.Check("watcher: 401 asks for a login once and is not also reported as a failure", string.Join("|", log) == $"login {j.Id}", string.Join("|", log));
                Move(w, j, JobState.Queued); Move(w, j, JobState.Downloading);
                Move(w, j, JobState.Failed, failure: unauthorized);
                test.Check("watcher: a new 401 after a retry asks again", log.Count == 2);
                Move(w, k, JobState.Failed, failure: unauthorized);
                test.Check("watcher: the last link of a batch failing with 401 asks for a login and still ends the batch, counted as failed",
                    log.Count == 4 && log[2] == $"login {k.Id}" && log[3] == "batch L: 0 completed, 1 failed", string.Join("|", log));
                var d = Mk(); RunAll(w, d);
                Move(w, d, JobState.Failed, failure: JobFailure.From(new InsufficientSpaceException(@"not enough disk space on D:\: need 401 MB, free 12 MB")));
                test.Check("watcher: a disk message that mentions 401 is reported as a failure, not a login need", log.Count == 5 && log[4].StartsWith("failed " + d.Id), string.Join("|", log));
                var old = Mk(); RunAll(w, old); Move(w, old, JobState.Failed, error: "HTTP 401 Unauthorized");
                test.Check("watcher: Error text alone never asks for a login", log.Count == 6 && log[5].StartsWith("failed " + old.Id), string.Join("|", log));
            }

            // jobs restored from disk: the first change seen is a starting point, not a transition
            {
                var w = Watch(out var log, out _);
                var done = Mk(); var failed = Mk(); var batchDone = Mk("B9", "Old");
                done.Restore(new JobRecord { Id = done.Id, Request = done.Request, State = JobState.Completed, FilePath = Path.Combine(test.Root, "old.bin") });
                failed.Restore(new JobRecord { Id = failed.Id, Request = failed.Request, State = JobState.Failed, Failure = new JobFailure(FailureKind.Http, "HTTP 500") { HttpStatus = 500 } });
                batchDone.Restore(new JobRecord { Id = batchDone.Id, Request = batchDone.Request, State = JobState.Completed, FilePath = Path.Combine(test.Root, "b9.bin") });
                foreach (var x in new[] { done, failed, batchDone }) { x.SpeedLimitKBps = 100; w.JobChanged(x); } // SpeedLimitKBps raises Changed, like the progress window or IPC "limit"
                test.Check("watcher: changing a restored finished job's speed limit reports no completion, failure or batch", log.Count == 0, string.Join("|", log));
                failed.SetState(JobState.Queued); w.JobChanged(failed); failed.SetState(JobState.Downloading); w.JobChanged(failed);
                Move(w, failed, JobState.Completed, file: Path.Combine(test.Root, "again.bin"));
                test.Check("watcher: a restored job that is run again is reported when it ends", log.Count == 1 && log[0] == "done " + failed.Id, string.Join("|", log));
            }

            // "when all done"
            {
                var w = Watch(out var log, out _);
                var j = Mk(); var k = Mk();
                w.Tick();
                test.Check("all done: nothing armed does nothing", log.Count == 0 && w.Pending == AfterDoneAction.None);
                w.Arm(AfterDoneAction.Exit);
                w.Tick();
                test.Check("all done: armed but nothing ever active does not fire", log.Count == 0 && w.Pending == AfterDoneAction.Exit);
                RunAll(w, j, k);
                w.Tick();
                Move(w, j, JobState.Completed); w.Tick();
                test.Check("all done: waits while one armed job is still active", log.All(s => !s.StartsWith("alldone")));
                Move(w, k, JobState.Finalizing); w.Tick();
                test.Check("all done: a finalizing job still counts as active", log.All(s => !s.StartsWith("alldone")));
                Move(w, k, JobState.Completed);
                w.Tick(); w.Tick();
                test.Check("all done: fires once after the last active job completes, then disarms", log.Count(s => s == "alldone Exit") == 1 && w.Pending == AfterDoneAction.None, string.Join("|", log));
            }
            {
                var w = Watch(out var log, out _);
                var j = Mk(); var k = Mk();
                w.Arm(AfterDoneAction.Shutdown);
                RunAll(w, j, k); w.Tick();
                Move(w, j, JobState.Completed); Move(w, k, JobState.Paused); w.Tick(); w.Tick();
                test.Check("all done: a paused job blocks it, and it stays armed", !log.Contains("alldone Shutdown") && !log.Contains("allcanceled") && w.Pending == AfterDoneAction.Shutdown);
                Move(w, k, JobState.Queued); Move(w, k, JobState.Downloading); w.Tick();
                Move(w, k, JobState.Completed); w.Tick();
                test.Check("all done: fires after the paused job is resumed and completes", log.Contains("alldone Shutdown"));
            }
            {
                var w = Watch(out var log, out _);
                var j = Mk();
                w.Arm(AfterDoneAction.Sleep);
                RunAll(w, j); w.Tick();
                Move(w, j, JobState.Failed, error: "HTTP 500"); w.Tick(); w.Tick();
                test.Check("all done: nothing completed cancels the action without running it", log.Count(s => s == "allcanceled") == 1 && !log.Any(s => s.StartsWith("alldone")) && w.Pending == AfterDoneAction.None, string.Join("|", log));
            }
            {
                var w = Watch(out var log, out _);
                var old = Mk(); var j = Mk();
                Move(w, old, JobState.Completed);
                w.Arm(AfterDoneAction.Exit);
                RunAll(w, j); w.Tick();
                Move(w, j, JobState.Failed, error: "x"); w.Tick();
                test.Check("all done: an earlier completed job does not count, only the armed ones", log.Contains("allcanceled") && !log.Any(s => s.StartsWith("alldone")));
            }
            {
                var w = Watch(out var log, out _);
                var j = Mk();
                w.Arm(AfterDoneAction.Exit); RunAll(w, j); w.Tick();
                w.Arm(AfterDoneAction.Hibernate);
                Move(w, j, JobState.Completed); w.Tick();
                test.Check("all done: re-arming forgets what was seen before, so it does not fire", log.Count(s => s.StartsWith("alldone")) == 0 && w.Pending == AfterDoneAction.Hibernate);
                var k = Mk(); RunAll(w, k); w.Tick(); Move(w, k, JobState.Completed); w.Tick();
                test.Check("all done: the new arming fires on the next active job set", log.Contains("alldone Hibernate"));
            }
        }
    }
}
