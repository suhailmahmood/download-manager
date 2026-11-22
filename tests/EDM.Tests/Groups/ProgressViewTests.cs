/// <summary>The progress window's texts for each kind of moment in a job's life.</summary>
static class ProgressViewTests
{
    [Group("presentation: progress view")]
    static Task Texts(TestContext test)
    {
        const long MB = 1L << 20;
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        ProgressView.Facts F(JobState state, double fraction = -1, long got = 0, long expected = -1, long total = -1, double speed = 0, int limit = 0,
            DateTime? completed = null, int active = 0, int tracks = 1, bool live = false) =>
            new(state, "a.bin", fraction, live, false, got, expected, total, speed, limit, t0, completed, active, tracks, 8);
        static string Show(ProgressView v) => $"{v.Title} | {v.Percent} | {v.Status} | {v.Done} | {v.Speed} | {v.EtaLabel} | {v.Eta} | {v.Connections}";

        var dl = ProgressView.Of(F(JobState.Downloading, 0.25, MB, 4 * MB, speed: MB, active: 3));
        test.Check("downloading: percent in the title, sizes beside the bar, what is left, speed, time left, connections",
            dl.Title == $"{0.25:P0}  a.bin" && dl.Percent == 0.25.ToString("P1") && dl.Fraction == 0.25 && dl.Status == "1 MB of 4 MB"
            && dl.Done == "1 MB of 4 MB  ·  3 MB left" && dl.Speed == "1 MB/s" && dl.EtaLabel == "Time left" && dl.Eta == "3s" && dl.Connections == "3 of 8", Show(dl));

        var capped = ProgressView.Of(F(JobState.Downloading, 0.25, MB, 4 * MB, speed: MB, limit: 500, active: 5, tracks: 2));
        test.Check("downloading: the cap is named, two tracks double the connections", capped.Speed == "1 MB/s  (capped at 500 KB/s)" && capped.Connections == "5 of 16", Show(capped));

        var unknown = ProgressView.Of(F(JobState.Downloading));
        test.Check("downloading, nothing known yet: the name alone, the state, dashes",
            unknown.Title == "a.bin" && unknown.Percent == "" && unknown.Fraction == 0 && unknown.Status == "Downloading" && unknown.Done == "-"
            && unknown.Speed == "-" && unknown.Eta == "-" && unknown.Connections == "0 of 8", Show(unknown));

        var live = ProgressView.Of(F(JobState.Downloading, got: 3 * MB, speed: MB, live: true));
        test.Check("live stream: the size so far without a total, no time left", live.Status == "3 MB" && live.Done == "3 MB" && live.Eta == "-", Show(live));
        var liveStart = ProgressView.Of(F(JobState.Downloading, live: true));
        test.Check("live stream before the first bytes: the state", liveStart.Status == "Recording live stream", Show(liveStart));

        var paused = ProgressView.Of(F(JobState.Paused, 0.25, MB, 4 * MB, speed: MB));
        test.Check("paused: the state before the sizes, no speed, time left or connections",
            paused.Status == "Paused · 1 MB of 4 MB" && paused.Done == "1 MB of 4 MB  ·  3 MB left" && paused.Speed == "-" && paused.Eta == "-" && paused.Connections == "-", Show(paused));
        var pausedEmpty = ProgressView.Of(F(JobState.Paused));
        test.Check("paused before the first bytes: the state alone", pausedEmpty.Status == "Paused" && pausedEmpty.Done == "-", Show(pausedEmpty));

        var failed = ProgressView.Of(F(JobState.Failed, 0.5, 2 * MB, 4 * MB));
        test.Check("failed: the state, the sizes in the details", failed.Status == "Failed" && failed.Done == "2 MB of 4 MB  ·  2 MB left" && failed.Title == $"{0.5:P0}  a.bin", Show(failed));

        var queued = ProgressView.Of(F(JobState.Queued));
        test.Check("queued: the state", queued.Status == "Queued" && queued.Percent == "" && queued.Done == "-", Show(queued));

        var done = ProgressView.Of(F(JobState.Completed, 1, 10 * MB, 10 * MB, 10 * MB, completed: t0.AddSeconds(10)));
        test.Check("completed: named so in the title, the size, the average speed and the time taken",
            done.Title == "Completed: a.bin" && done.Percent == 1.0.ToString("P1") && done.Fraction == 1 && done.Status == "10 MB of 10 MB" && done.Done == "10 MB"
            && done.Speed == "1 MB/s average" && done.EtaLabel == "Time taken" && done.Eta == "10s" && done.Connections == "-", Show(done));
        var quick = ProgressView.Of(F(JobState.Completed, 1, 10 * MB, 10 * MB, 10 * MB, completed: t0.AddMilliseconds(500)));
        test.Check("completed in under a second: no average speed", quick.Speed == "-" && quick.Eta == "0s", Show(quick));
        var undated = ProgressView.Of(F(JobState.Completed, -1, 0, -1, 0));
        test.Check("completed without a finish time or bytes: dashes, 100 %, the state", undated.Speed == "-" && undated.Eta == "-" && undated.Percent == 1.0.ToString("P1")
            && undated.Status == "Completed" && undated.Done == "0 B", Show(undated));

        var job = new DownloadJob(new DownloadRequest { Url = "http://x.test/files/a.bin" }, new AppConfig());
        var fresh = ProgressView.Of(job, 8);
        test.Check("from a job: a new one is queued under its URL's file name", fresh.Name == "a.bin" && fresh.Title == "a.bin" && fresh.Status == "Queued" && fresh.Connections == "-", Show(fresh));
        return Task.CompletedTask;
    }
}
