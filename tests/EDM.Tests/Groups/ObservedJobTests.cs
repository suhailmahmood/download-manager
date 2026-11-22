/// <summary>What a view sees of a real job: states, fraction, speed and sizes for every strategy.</summary>
static class ObservedJobTests
{
    [Group("job: observed states, fraction and speed")]
    static async Task ObservedRuns(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a real job of each strategy, watched through Changed the way a view watches it: HTTP with segments, HLS, and (with ffmpeg) video+audio
        async Task Observe(string name, DownloadRequest rq, AppConfig cfg)
        {
            var job = new DownloadJob(rq, cfg);
            var states = new List<JobState>(); var fracs = new List<double>(); var speeds = new List<double>();
            job.Changed += j =>
            {
                lock (states) { if (states.Count == 0 || states[^1] != j.State) states.Add(j.State); fracs.Add(j.Fraction); speeds.Add(j.Speed); }
            };
            await job.RunAsync();
            List<JobState> st; List<double> fr, sd; lock (states) { st = states.ToList(); fr = fracs.ToList(); sd = speeds.ToList(); }
            var seen = fr.Where(f => f >= 0).ToList();
            var order = string.Join(">", st);
            test.Check($"{name}: states end Finalizing > Completed", job.State == JobState.Completed && st.Count >= 3 && st[^1] == JobState.Completed && st[^2] == JobState.Finalizing && order.Contains("Downloading"), order + " " + job.Error);
            test.Check($"{name}: fraction is monotonic and ends at 1", seen.Zip(seen.Skip(1), (a, b) => b >= a).All(x => x) && job.Fraction == 1, string.Join(",", seen.Select(f => f.ToString("F2"))));
            test.Check($"{name}: speed is finite, never negative and 0 when done", sd.All(s => s >= 0 && double.IsFinite(s)) && job.Speed == 0, $"max {sd.DefaultIfEmpty(0).Max():F0}");
            test.Check($"{name}: Downloaded and Total agree with the file", job.Downloaded == job.Total && job.Total == new FileInfo(job.FilePath!).Length, $"{job.Downloaded}/{job.Total}");
        }
        var d1 = test.Dir("obs-http");
        await Observe("job http", new DownloadRequest { Url = baseUrl + "/file?mb=12", OutputDir = d1, Connections = 4 }, test.Cfg(d1));
        var d2 = test.Dir("obs-hls");
        await Observe("job hls", new DownloadRequest { Url = baseUrl + "/hls/index.m3u8", OutputDir = d2, Connections = 4, FileName = "o.ts" }, test.Cfg(d2));
        if (await test.MediaAsync("job pair"))
        {
            var d3 = test.Dir("obs-pair");
            await Observe("job pair", new DownloadRequest { Url = baseUrl + "/media/video.mp4", AudioUrl = baseUrl + "/media/audio.m4a", OutputDir = d3, FileName = "o.mp4" }, test.Cfg(d3));
        }
    }

    [Group("job: speed reading under a 2 MB/s cap", Tier.Slow)]
    static async Task SpeedReading(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // speed is read the same way for every strategy: smoothed, and close to the true rate while limited
        var d4 = test.Dir("obs-speed");
        var lim = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=6&rate=0", OutputDir = d4, Connections = 4, SpeedLimitKBps = 2048 }, test.Cfg(d4));
        double peak = 0; lim.Changed += j => peak = Math.Max(peak, j.Speed);
        await lim.RunAsync();
        test.Check("speed: a 2 MB/s cap shows as about 2 MB/s", lim.State == JobState.Completed && peak > 1.0 * 1024 * 1024 && peak < 4.0 * 1024 * 1024, $"peak {peak / 1024 / 1024:F2} MB/s");
    }
}
