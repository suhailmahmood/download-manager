namespace EDM.Transfers;

/// <summary>
/// Audio+video delivered as two separate files (YouTube-style players, browser extension reports both URLs).
/// Each file goes through the normal multi-connection engine, so it is resumable; then ffmpeg merges them.
/// </summary>
static class Pair
{
    /// <summary>
    /// Downloads one URL to the workspace's file for <paramref name="track"/> using a nested <see cref="DownloadJob"/>
    /// and reports the track's size, bytes, segments and connections to <paramref name="run"/>.
    /// </summary>
    public static async Task FetchFileAsync(IJobRun run, string url, Track track)
    {
        var ws = run.Workspace!; var rq = run.Request; var ct = run.Token;
        var dest = ws.TrackFile(track);
        var tmpDir = ws.TrackWork(track);
        Directory.CreateDirectory(tmpDir);
        var sub = new DownloadJob(new DownloadRequest
        {
            Url = url, Referrer = rq.Referrer, UserAgent = rq.UserAgent, Cookie = rq.Cookie, Headers = rq.Headers,
            FileName = Path.GetFileName(ws.TrackJob(track).FinalPath), OutputDir = tmpDir, Connections = rq.Connections, PrivateWorkDir = true,
        }, run.Config, run.Limiter) { GuardBytes = run.GuardBytes, TrustSource = run.TrustSource };
        sub.Changed += j =>
        {
            // before Downloading the nested job has no bytes yet; once it is there, its first value is what a resume already had
            if (j.State is not (JobState.Downloading or JobState.Finalizing or JobState.Completed)) return;
            run.SetTotal(track, j.Total);
            run.Report(track, j.Downloaded);
        };
        Log.Write("job", $"{track} track runs as {sub.Id}: {Log.Url(url)}");
        // stays after the track finishes, so the segment map keeps showing it
        run.ShowTrack(track, new TrackView(() => sub.SegmentMap().Segments, () => sub.ActiveConnections, () => sub.Downloaded));
        await sub.RunAsync(ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
        // the track's own failure goes up whole: a source change keeps its Problem, a 401 its status
        if (sub.State != JobState.Completed) throw new TrackFailedException(sub.Failure ?? new JobFailure(FailureKind.Other, sub.Error ?? "track download failed"));
        File.Move(sub.FilePath!, dest, overwrite: true);
        try { Directory.Delete(tmpDir, true); } catch { }
    }

    public static async Task RunAsync(IJobRun run)
    {
        var rq = run.Request;
        var ws = DownloadWorkspace.ForStream(run, ".mp4");
        run.BeginDownloading(Track.Video, Track.Audio);
        var v = ws.TrackFile(Track.Video); var a = ws.TrackFile(Track.Audio);
        // both tracks at once: each gets the full connection count (they usually come from the same CDN).
        // Each track retries on its own; one that still fails cancels the other, and its failure ends the job.
        await SegmentTracks.RunTracksAsync(run.Token,
            c => FetchOrReuse(new TokenRun(run, c), Track.Video, rq.Url, v),
            c => FetchOrReuse(new TokenRun(run, c), Track.Audio, rq.AudioUrl!, a)).ConfigureAwait(false);
        run.BeginFinishing();
        await ws.FinishTracksAsync(run.Config, new List<string> { v, a }, run.Token).ConfigureAwait(false);
    }

    /// <summary>A track file that an earlier run already completed counts as done; otherwise it is fetched.</summary>
    static Task FetchOrReuse(IJobRun run, Track track, string url, string file)
    {
        if (!File.Exists(file)) return FetchFileAsync(run, url, track);
        long len = new FileInfo(file).Length;
        run.SetTotal(track, len);
        run.Report(track, len);
        return Task.CompletedTask;
    }
}
