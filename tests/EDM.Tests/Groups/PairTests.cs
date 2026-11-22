/// <summary>Separate video and audio URLs downloaded side by side and merged with ffmpeg.</summary>
static class PairTests
{
    [Group("pair: ffmpeg merge")]
    static async Task Merge(TestContext test)
    {
        if (!await test.MediaAsync("pair merge")) return;
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // separate audio + video URLs (what the extension sends for YouTube-style players)
        var dir = test.Dir("pair");
        var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/media/video.mp4", AudioUrl = baseUrl + "/media/audio.m4a", OutputDir = dir, Connections = 4, FileName = "p.mp4" }, test.Cfg(dir));
        await job.RunAsync();
        var info = job.State == JobState.Completed ? Media.FfRun("-hide_banner", "-i", job.FilePath!) : "";
        test.Check("audio URL + video URL: both downloaded, merged into one MP4", job.State == JobState.Completed && info.Contains("Video:") && info.Contains("Audio:"), job.Error ?? "");
        test.Check("pair: no temp files left behind", Directory.GetFileSystemEntries(dir).Length == 1, string.Join(",", Directory.GetFileSystemEntries(dir).Select(Path.GetFileName)));
    }

    [Group("pair: no ffmpeg keeps the tracks", Exclusive = true)]
    static async Task NoFfmpeg(TestContext test)
    {
        if (!await test.MediaAsync("pair without ffmpeg")) return;
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // ffmpeg missing: tracks kept, clear message
        var dir = test.Dir("noff");
        var cfg = test.Cfg(dir); cfg.FfmpegPath = Path.Combine(dir, "nope.exe");
        var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/media/video.mp4", AudioUrl = baseUrl + "/media/audio.m4a", OutputDir = dir, FileName = "n.mp4" }, cfg);
        await WithoutPath(() => job.RunAsync());
        test.Check("no ffmpeg: fails clearly and keeps the downloaded tracks", job.State == JobState.Failed && (job.Error ?? "").Contains("ffmpeg not found") && File.Exists(Path.Combine(dir, "n.mp4.v.part")) && File.Exists(Path.Combine(dir, "n.mp4.a.part")), job.Error ?? "");
    }

    [Group("pair: a failing track cancels its sibling")]
    static async Task SiblingFails(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // a slow video track stops as soon as the audio track fails for good, and the audio track's error is the one reported
        var dir = test.Dir("pair-fail");
        var sw = Stopwatch.StartNew();
        var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=16&rate=262144", AudioUrl = baseUrl + "/no-such-audio", OutputDir = dir, Connections = 1, FileName = "pf.mp4" }, test.Cfg(dir));
        await job.RunAsync();
        test.Check("pair: a failing track cancels its sibling and its error is reported", job.State == JobState.Failed && (job.Error ?? "").Contains("404") && sw.Elapsed.TotalSeconds < 12, $"{sw.Elapsed.TotalSeconds:F1}s {job.Error}");
    }

    [Group("pair: states, fraction and segment bar without ffmpeg", Exclusive = true)]
    static async Task ProgressWithoutFfmpeg(TestContext test)
    {
        var server = await test.ServerAsync(); var baseUrl = server.Url;
        // video+audio of different sizes; the merge fails (no ffmpeg) but everything before it is the real pair path
        var dir = test.Dir("obs-pair-noff");
        var cfg = test.Cfg(dir); cfg.FfmpegPath = Path.Combine(dir, "nope.exe");
        var job = new DownloadJob(new DownloadRequest { Url = baseUrl + "/file?mb=4", AudioUrl = baseUrl + "/file?mb=2", OutputDir = dir, FileName = "q.mp4" }, cfg);
        var fr = new List<double>(); var st = new List<JobState>();
        job.Changed += j => { lock (fr) { fr.Add(j.Fraction); if (st.Count == 0 || st[^1] != j.State) st.Add(j.State); } };
        await WithoutPath(() => job.RunAsync());
        List<double> seen; lock (fr) seen = fr.Where(f => f >= 0).ToList();
        test.Check("pair: states Probing > Downloading > Finalizing > Failed without ffmpeg", string.Join(">", st) == "Probing>Downloading>Finalizing>Failed", string.Join(">", st));
        test.Check("pair: fraction is monotonic and reaches 1 when both tracks are in", seen.Zip(seen.Skip(1), (a, b) => b >= a).All(x => x) && seen[^1] == 1, string.Join(",", seen.Select(f => f.ToString("F2"))));
        var map = job.SegmentMap();
        test.Check("pair: the segment bar covers both tracks end to end, the 4 MB one first", map.Total == 6L * 1024 * 1024 && map.Segments.Length > 0 && map.Segments[^1].End == map.Total, $"{map.Total} {map.Segments.Length} segments");
    }
}
