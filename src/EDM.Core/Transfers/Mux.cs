using System.Diagnostics;

namespace EDM.Transfers;

/// <summary>Merges separate audio and video tracks with ffmpeg (stream copy, no re-encode).</summary>
public static class Mux
{
    public static string? FindFfmpeg(AppConfig cfg) => Tools.Find(cfg.FfmpegPath, "ffmpeg.exe");

    public static async Task RunAsync(AppConfig cfg, string[] inputs, string output, CancellationToken ct)
    {
        var ff = FindFfmpeg(cfg) ?? throw new FileNotFoundException(
            "ffmpeg not found. Run: edm config ffmpeg <path-to-ffmpeg.exe>");
        var psi = new ProcessStartInfo(ff) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y" }) psi.ArgumentList.Add(a);
        foreach (var i in inputs) { psi.ArgumentList.Add("-i"); psi.ArgumentList.Add(i); }
        // two inputs: the video of the first and the audio of the second; one input: all of it, rewrapped
        if (inputs.Length > 1) foreach (var a in new[] { "-map", "0:v:0?", "-map", "1:a:0?" }) psi.ArgumentList.Add(a);
        foreach (var a in new[] { "-c", "copy", "-movflags", "+faststart" }) psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(output);
        Log.Write("mux", $"ffmpeg merges {inputs.Length} input(s) into {output}");
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("cannot start ffmpeg");
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var err = p.StandardError.ReadToEndAsync(ct);
        var stdout = p.StandardOutput.ReadToEndAsync(ct); // never used: read only so ffmpeg cannot block on a full pipe
        // a read cut short when the run is canceled and the process disposed must not end as an unobserved task exception
        Observe(err); Observe(stdout);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (p.ExitCode != 0)
        {
            var text = (await err.ConfigureAwait(false)).Trim();
            Log.Write("mux", $"ffmpeg failed with exit code {p.ExitCode}: {text}");
            throw new InvalidDataException("ffmpeg failed: " + text);
        }
        Log.Write("mux", "ffmpeg done");
    }

    static void Observe(Task t) =>
        t.ContinueWith(static x => _ = x.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
