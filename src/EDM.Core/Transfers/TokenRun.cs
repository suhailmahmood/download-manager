namespace EDM.Transfers;

/// <summary>The job's run with another cancellation token, so a track can be cancelled when its sibling fails.</summary>
sealed class TokenRun(IJobRun run, CancellationToken token) : IJobRun
{
    public DownloadRequest Request => run.Request;
    public AppConfig Config => run.Config;
    public SpeedLimiter Limiter => run.Limiter;
    public CancellationToken Token => token;
    public string? FilePath => run.FilePath;
    public DownloadWorkspace? Workspace => run.Workspace;
    public long GuardBytes => run.GuardBytes;
    public bool TrustSource => run.TrustSource;
    public void Adopt(DownloadWorkspace ws) => run.Adopt(ws);
    public void BeginDownloading(params Track[] tracks) => run.BeginDownloading(tracks);
    public void SetTotal(Track track, long total, bool estimate = false) => run.SetTotal(track, total, estimate);
    public void Report(Track track, long received) => run.Report(track, received);
    public void MarkLive() => run.MarkLive();
    public void ShowTrack(Track track, TrackView? view) => run.ShowTrack(track, view);
    public void BeginFinishing() => run.BeginFinishing();
}
