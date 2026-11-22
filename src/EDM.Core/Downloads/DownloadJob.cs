namespace EDM.Downloads;

public enum JobState { Queued, Probing, Downloading, Finalizing, Completed, Failed, Paused }

/// <summary>What stopped a download whose partial is too big to throw away silently; the user decides what happens next.</summary>
public enum SourceProblem
{
    None,
    /// <summary>The link now returns a web page instead of the file (expired link, login page).</summary>
    WebPage,
    /// <summary>The file on the server is not the one the partial came from (size or validator changed).</summary>
    FileChanged,
}

/// <summary>How <see cref="DownloadManager.Relink"/> applies a fresh link to a job.</summary>
public enum RelinkKind
{
    /// <summary>New URL or login for a job that awaits no decision: the next run checks the source as usual.</summary>
    Refresh,
    /// <summary>The link was checked to serve the file the partial came from (see <see cref="SourceCheck"/>): the next run trusts it once.</summary>
    SameFile,
    /// <summary>The user chose to start over: the partial is deleted and the next run downloads from byte 0.</summary>
    StartOver,
}

/// <summary>How a run ended: Completed, Paused (its token was canceled) or Failed with <see cref="Failure"/>.</summary>
readonly record struct RunEnd(JobState State, JobFailure? Failure = null);

/// <summary>
/// One download: its state, the retry rounds of a run, and the choice of transfer strategy (<see cref="SegmentedHttp"/>,
/// <see cref="Hls"/>, <see cref="Dash"/>, <see cref="Pair"/>), each run through an <see cref="IJobRun"/>.
/// A run moves the job through its phases (Probing, Downloading, Finalizing) and returns how it ended (<see cref="RunEnd"/>); whoever
/// started the run applies that end (<see cref="Settle"/>). In the engine that is <see cref="DownloadManager"/>, which also owns the run's
/// cancellation and writes Queued and Paused. Usable without any UI: <c>new DownloadJob(request, config).RunAsync(token)</c> applies it itself.
/// </summary>
public sealed partial class DownloadJob
{
    /// <summary>A read that brings no bytes for this long is dropped and retried like a broken connection.</summary>
    internal TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public string Id { get; }
    public DateTime CreatedUtc { get; internal set; } = DateTime.UtcNow;
    /// <summary>When the download finished; null while unfinished.</summary>
    public DateTime? CompletedUtc { get; internal set; }
    public DownloadRequest Request { get; }
    public JobState State { get; private set; } = JobState.Queued;
    /// <summary>The text shown for a Failed job: <see cref="Failure"/>'s message.</summary>
    public string? Error => Failure?.Message;
    /// <summary>Why the job is Failed, classified where the run ended; null for any other state. Decisions (login prompt, relink) read this, not <see cref="Error"/>.</summary>
    public JobFailure? Failure { get; private set; }
    /// <summary>True when the server gave no length and the body was close-delimited (HTTP/1.x, no chunking): a dropped connection looks like a clean end, so the file may be truncated.</summary>
    public bool SizeUnverified { get; private set; }
    public string? FilePath { get; private set; }
    /// <summary>Why this Failed job needs a decision from the user before it can go on (<see cref="Failure"/>'s problem); None otherwise. See <see cref="SourceProblem"/>.</summary>
    public SourceProblem Problem => Failure?.Problem ?? SourceProblem.None;
    /// <summary>A partial at least this big is never discarded silently when the source changed. Tests lower it.</summary>
    internal long GuardBytes { get; init; } = 250L * 1024 * 1024;
    public long Total { get; private set; } = -1;
    public long Downloaded { get; private set; }
    /// <summary>Size of the whole download over all tracks as far as it can be told (see <see cref="JobProgress.ExpectedTotal"/>), -1 while unknown. Basis of the time left.</summary>
    public long ExpectedTotal { get; internal set; } = -1;
    /// <summary>Share done over all tracks, -1 while unknown. Composed by <see cref="JobProgress"/>.</summary>
    public double Fraction { get; private set; } = -1;
    public double Speed { get; private set; } // bytes/s, smoothed
    /// <summary>True while recording a live HLS stream. Canceling the run (pause) then ends the recording and keeps the file.</summary>
    public bool IsLive { get; private set; }
    public int ActiveConnections => _run?.Connections() ?? 0;
    /// <summary>Bytes downloaded right now. <see cref="Downloaded"/> only moves when tracks report, which for the tracks of a video+audio download is a few times a second.</summary>
    public long LiveDownloaded => Math.Max(Downloaded, _run?.LiveBytes() ?? 0);
    /// <summary>Tracks still downloading (a finished track no longer uses connections); 1 for a single stream.</summary>
    public int RunningTracks => _run?.RunningTracks() ?? 1;
    public string Url => Request.Url;
    public event Action<DownloadJob>? Changed;
    /// <summary>Completes when the current run has ended (set by <see cref="DownloadManager"/>).</summary>
    public Task Completion { get; internal set; } = Task.CompletedTask;

    internal void SetState(JobState s) { SetStateQuiet(s); Notify(); }
    /// <summary>Sets the state without raising <see cref="Changed"/>, for a caller holding a lock; it calls <see cref="Notify"/> after leaving it.</summary>
    internal void SetStateQuiet(JobState s) { State = s; if (s == JobState.Completed) CompletedUtc = DateTime.UtcNow; }

    /// <summary>Applies how a run ended, without raising <see cref="Changed"/> (like <see cref="SetStateQuiet"/>).</summary>
    internal void Settle(RunEnd end)
    {
        Speed = 0;
        if (end.State == JobState.Completed) Fraction = 1;
        Failure = end.Failure;
        SetStateQuiet(end.State);
    }
    internal void Notify() { try { Changed?.Invoke(this); } catch { } }
    /// <summary>The finished file now lives at <paramref name="path"/> (see <see cref="DownloadManager.FileMoved"/>).</summary>
    internal void MovedTo(string path) { FilePath = path; Notify(); }

    /// <summary>Per-download speed cap in KB/s (0 = none). Takes effect immediately on a running download.</summary>
    public int SpeedLimitKBps
    {
        get => Request.SpeedLimitKBps;
        set { Request.SpeedLimitKBps = Math.Max(0, value); _limiter.BytesPerSecond = (long)Request.SpeedLimitKBps * 1024; Notify(); }
    }

    /// <summary>
    /// What the segment bar draws: byte ranges as they are being fetched (the tracks of a video+audio download
    /// laid end to end) and the length the bar stands for. Empty ranges for HLS or before the probe finishes.
    /// </summary>
    public SegmentMapSnapshot SegmentMap() => _run?.Map() ?? new SegmentMapSnapshot(Array.Empty<SegmentInfo>(), Total);

    volatile Run? _run;
    readonly HttpResume _resume = new();
    readonly AppConfig _cfg;
    readonly SpeedLimiter _limiter;

    public DownloadJob(DownloadRequest req, AppConfig cfg, SpeedLimiter? limiter = null, string? id = null)
    {
        Request = req; _cfg = cfg; _limiter = new SpeedLimiter { Parent = limiter };
        _limiter.BytesPerSecond = (long)Math.Max(0, req.SpeedLimitKBps) * 1024;
        Id = id ?? Guid.NewGuid().ToString("N")[..8];
    }

    internal void Restore(JobRecord r)
    {
        State = r.State is JobState.Completed or JobState.Failed ? r.State : JobState.Paused;
        FilePath = r.FilePath; Total = r.Total; Downloaded = r.Downloaded; Failure = r.Failure; CreatedUtc = r.CreatedUtc; CompletedUtc = r.CompletedUtc; SizeUnverified = r.SizeUnverified;
        if (Total > 0) Fraction = Math.Min(1, (double)Downloaded / Total);
        if (State == JobState.Completed) Fraction = 1;
    }

    /// <summary>
    /// Runs the download on its own and applies how it ended. Canceling <paramref name="ct"/> stops it with its progress kept (Paused),
    /// so it can run again. In the engine <see cref="DownloadManager"/> runs its jobs instead.
    /// </summary>
    public async Task RunAsync(CancellationToken ct = default)
    {
        Settle(await RunPhasesAsync(ct).ConfigureAwait(false));
        Notify();
    }

    /// <summary>One run through the phases (Probing, Downloading, Finalizing). Returns how it ended and leaves applying that to the caller; never throws.</summary>
    internal async Task<RunEnd> RunPhasesAsync(CancellationToken ct)
    {
        // the trust given by a SameFile relink covers the run that follows it only, however that run ends
        try { return await RunCoreAsync(ct).ConfigureAwait(false); }
        finally
        {
            _resume.TrustSource = false;
            // a partial left on disk keeps the name taken; a run that ended before writing one gives it up
            if (FilePath != null) DownloadWorkspace.Release(FilePath);
        }
    }

    async Task<RunEnd> RunCoreAsync(CancellationToken ct)
    {
        Failure = null; SizeUnverified = false; Speed = 0; _run = null;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Log.Write("job", $"{Id} run starts: {Log.Url(Request.Url)}{(Request.AudioUrl != null ? " + audio " + Log.Url(Request.AudioUrl) : "")}, referrer {(string.IsNullOrEmpty(Request.Referrer) ? "none" : Log.Url(Request.Referrer))}, {Request.Headers.Count} header(s), cookie {(string.IsNullOrEmpty(Request.Cookie) ? "no" : "yes")}, already {Downloaded} of {Total}");
        try
        {
            ct.ThrowIfCancellationRequested();
            SetState(JobState.Probing);
            while (true)
            {
                try { await RunOnceAsync(ct).ConfigureAwait(false); break; }
                catch (RangeNotSupportedException) when (!_resume.ForceSingle) { Log.Write("job", $"{Id} server cannot do ranges, starting again with one connection"); _resume.ForceSingle = true; }
                catch (FileChangedException) when (!_resume.ForceFresh)
                {
                    Log.Write("job", $"{Id} file on the server changed, starting over");
                    if (GuardedPartial()) throw new SourceChangedException(SourceProblem.FileChanged, FileChangedText);
                    _resume.ForceFresh = true;
                }
            }
            // the finished file is the truth about size
            try { if (FilePath != null && File.Exists(FilePath)) Total = Downloaded = new FileInfo(FilePath).Length; } catch { }
            Log.Write("job", $"{Id} completed in {clock.Elapsed.TotalSeconds:0.0} s: {FilePath}, {Total} bytes");
            return new(JobState.Completed);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { Log.Write("job", $"{Id} paused after {clock.Elapsed.TotalSeconds:0.0} s at {Downloaded} of {Total}"); return new(JobState.Paused); }
        catch (Exception e)
        {
            var f = JobFailure.From(e);
            Log.Write("job", $"{Id} failed after {clock.Elapsed.TotalSeconds:0.0} s: {f.Kind}{(f.HttpStatus is { } st ? " HTTP " + st : "")}, \"{f.Message}\", from {Log.Err(e)}, {Log.Url(Request.Url)}");
            return new(JobState.Failed, f);
        }
    }

    const string FileChangedText = "The file on the server has changed since this download started";
    const string WebPageText = "The saved URL now returns a web page instead of the file (expired URL or login page)";

    /// <summary>The job has a partial of its own that is big enough that losing it needs the user's say.</summary>
    bool GuardedPartial() => FilePath != null && DownloadWorkspace.Open(FilePath).PartBytesDone() >= GuardBytes;

    /// <summary>Throws away the partial and forgets everything learned about the file; the next run starts from byte 0.</summary>
    internal void DiscardPartial()
    {
        if (FilePath != null) DownloadWorkspace.Open(FilePath).DeleteTemp();
        FilePath = null; Total = -1; Downloaded = 0; Fraction = -1; ExpectedTotal = -1;
        Failure = null; _resume.ForceFresh = false;
        _run = null; // the last run's segment bar and byte counts belong to the discarded partial
    }

    /// <summary>
    /// Takes a fresh link: its URL (and its audio URL, for a video+audio job) and the cookie, referrer, user agent and headers it carries
    /// (an empty one keeps the job's). Clears <see cref="Problem"/>. <see cref="RelinkKind.SameFile"/> trusts the source for the next run,
    /// <see cref="RelinkKind.StartOver"/> discards the partial first. Only <see cref="DownloadManager.Relink"/> calls it, while no run is going.
    /// </summary>
    internal void TakeLink(DownloadRequest fresh, RelinkKind kind)
    {
        if (kind == RelinkKind.StartOver) DiscardPartial();
        Request.Url = fresh.Url;
        if (Request.AudioUrl != null && !string.IsNullOrEmpty(fresh.AudioUrl)) Request.AudioUrl = fresh.AudioUrl;
        if (!string.IsNullOrEmpty(fresh.Cookie)) Request.Cookie = fresh.Cookie;
        if (!string.IsNullOrEmpty(fresh.Referrer)) Request.Referrer = fresh.Referrer;
        if (!string.IsNullOrEmpty(fresh.UserAgent)) Request.UserAgent = fresh.UserAgent;
        foreach (var (k, v) in fresh.Headers.ToArray()) Request.Headers[k] = v;
        if (Failure is { Problem: not SourceProblem.None } f) Failure = f with { Problem = SourceProblem.None };
        if (kind == RelinkKind.SameFile) _resume.TrustSource = true;
    }

    /// <summary>The next run trusts a changed validator once; a track of a video+audio job takes this from the job that runs it.</summary>
    internal bool TrustSource { get => _resume.TrustSource; init => _resume.TrustSource = value; }

    /// <summary>A partial too big to discard silently stops the run with <paramref name="kind"/>, for the user to decide.</summary>
    void Guard(SourceProblem kind)
    {
        if (GuardedPartial()) throw new SourceChangedException(kind, kind == SourceProblem.WebPage ? WebPageText : FileChangedText);
    }

    // --------------------------------------------------------------- main flow
    async Task RunOnceAsync(CancellationToken ct)
    {
        using var run = new Run(this, ct);
        _run = run;
        if (Request.AudioUrl != null) { await Pair.RunAsync(run).ConfigureAwait(false); return; }
        if (SegmentedHttp.TryCommitComplete(run)) return;
        var probe = await SegmentedHttp.ProbeAsync(Request, _resume.ForceSingle, ct).ConfigureAwait(false);
        if (Dash.IsManifest(probe))
        {
            string text; using (probe.Response) text = await probe.Response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (Dash.LooksLikeMpd(text)) { await Dash.RunAsync(run, text, probe.FinalUri).ConfigureAwait(false); return; }
            throw new InvalidDataException("URL looked like DASH but is not an MPD manifest");
        }
        if (Hls.IsPlaylist(probe))
        {
            string text; using (probe.Response) text = await probe.Response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (Hls.LooksLikePlaylist(text)) { await Hls.RunAsync(run, text, probe.FinalUri).ConfigureAwait(false); return; }
            throw new InvalidDataException("URL looked like HLS but is not a playlist");
        }
        var http = new SegmentedHttp(run, _resume, Guard, StallTimeout);
        try { await http.RunAsync(probe).ConfigureAwait(false); }
        finally { if (http.SizeUnverified) SizeUnverified = true; }
    }
}
