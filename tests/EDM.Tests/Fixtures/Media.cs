/// <summary>
/// Real audio and video files made with ffmpeg, served under /media by every <see cref="TestServer"/>: a DASH stream
/// (dash/manifest.mpd), video.mp4 and audio.m4a. Made once, on first use. Set EDM_TEST_FFMPEG when ffmpeg is not on PATH.
/// </summary>
static class Media
{
    public static readonly string? Ffmpeg = Mux.FindFfmpeg(new AppConfig { FfmpegPath = Environment.GetEnvironmentVariable("EDM_TEST_FFMPEG") ?? "" });
    public static readonly string Dir = Path.Combine(Path.GetTempPath(), "edm-media-" + Guid.NewGuid().ToString("N")[..6]);
    static readonly Lazy<Task> Made = new(() => Task.Run(Make));

    /// <summary>Completes once the files exist; call only when <see cref="Ffmpeg"/> is set.</summary>
    public static Task ReadyAsync() => Made.Value;

    static void Make()
    {
        Directory.CreateDirectory(Path.Combine(Dir, "dash"));
        const string V = "testsrc=duration=6:size=320x240:rate=25", Au = "sine=frequency=440:duration=6";
        var runs = new[]
        {
            () => FfRun("-y", "-loglevel", "error", "-f", "lavfi", "-i", V, "-f", "lavfi", "-i", Au, "-c:v", "libx264", "-g", "50", "-pix_fmt", "yuv420p", "-c:a", "aac",
                "-f", "dash", "-seg_duration", "2", "-use_template", "1", "-use_timeline", "1", Path.Combine(Dir, "dash", "manifest.mpd").Replace('\\', '/')),
            () => FfRun("-y", "-loglevel", "error", "-f", "lavfi", "-i", V, "-c:v", "libx264", "-pix_fmt", "yuv420p", Path.Combine(Dir, "video.mp4")),
            () => FfRun("-y", "-loglevel", "error", "-f", "lavfi", "-i", Au, "-c:a", "aac", Path.Combine(Dir, "audio.m4a")),
        };
        Parallel.ForEach(runs, r => r());
    }

    /// <summary>Runs ffmpeg and returns what it wrote to stderr.</summary>
    public static string FfRun(params string[] args)
    {
        var psi = new ProcessStartInfo(Ffmpeg!) { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var pr = Process.Start(psi)!;
        var err = pr.StandardError.ReadToEndAsync(); pr.StandardOutput.ReadToEnd(); pr.WaitForExit();
        return err.Result;
    }

    public static void Delete() { try { Directory.Delete(Dir, true); } catch { } }
}
