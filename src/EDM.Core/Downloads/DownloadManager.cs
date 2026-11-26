namespace EDM.Downloads;

/// <summary>
/// The download list: queue with a concurrency limit, pause / resume / remove, a shared speed limiter, and
/// persistence so unfinished downloads survive a restart (they come back as Paused and resume from their
/// checkpoint). No UI dependency; the CLI daemon and the WPF app both host one of these.
/// </summary>
public sealed class DownloadManager : IDisposable
{
    readonly object _gate = new();
    readonly List<DownloadJob> _jobs = new();
    /// <summary>Running jobs, each with the source that cancels its run. Guarded by <see cref="_gate"/>.</summary>
    readonly Dictionary<DownloadJob, CancellationTokenSource> _runs = new();
    /// <summary>Where jobs.json and settings.json live; null when this manager keeps nothing on disk.</summary>
    readonly string? _dataDir;
    /// <summary>jobs.json and history.jsonl in <see cref="_dataDir"/>; null when this manager keeps nothing on disk.</summary>
    readonly JobStore? _store;
    readonly Timer? _saver;
    volatile bool _dirty;
    readonly KeepAwake _awake = new();
    long _lastSaveTicks = Environment.TickCount64;
    const long ProgressSaveMs = 10_000;
    /// <summary>When a failed save was last logged, so a save that keeps failing logs at most once a minute. Guarded by the store's save lock.</summary>
    long? _saveErrorLoggedTicks;
    const long SaveErrorLogMs = 60_000;
    /// <summary>Set when jobs.json could not be read at start: the damaged file was moved here and the list started empty. Null otherwise.</summary>
    public string? CorruptListFile => _store?.CorruptListFile;
    /// <summary>
    /// Set when jobs.json exists but could not be read or set aside (locked by another program): the list started empty and
    /// nothing is saved this session, so the file on disk is never overwritten with the empty list. Null otherwise.
    /// </summary>
    public string? ListLoadError => _store?.ListLoadError;
    bool _disposed;
    /// <summary>Jobs being removed: they must not be queued or restarted again.</summary>
    readonly HashSet<DownloadJob> _removing = new();

    public AppConfig Config { get; }
    public SpeedLimiter Limiter { get; } = new();
    public event Action<DownloadJob>? JobChanged;
    /// <summary>
    /// A job that was not in the list before (not raised for restored ones or for re-adding an existing URL).
    /// The first flag is true when the job was added together with others (several links at once), so a UI can skip a window per job.
    /// The second is true when the job was held for confirmation (see <see cref="ConfirmStarts"/>): it is Paused until someone resumes it.
    /// </summary>
    public event Action<DownloadJob, bool, bool>? JobAdded;

    /// <summary>
    /// Set by the GUI when the user wants to confirm each download before it starts. A single new download that arrives to be
    /// started without the user's say (from the browser, the CLI or the pipe) is then added Paused and reported as held by
    /// <see cref="JobAdded"/>. Downloads added together, added paused, or passed as confirmed (the user added them in EDM) start as usual.
    /// </summary>
    public bool ConfirmStarts { get; set; }

    /// <param name="dataDir">Where jobs.json lives. Null = %LOCALAPPDATA%\EDM. Pass <paramref name="persist"/>=false to keep nothing on disk.</param>
    /// <param name="readOnly">Load the list but never write it: another engine owns the data folder and keeps saving it.</param>
    public DownloadManager(AppConfig config, string? dataDir = null, bool persist = true, bool readOnly = false)
    {
        Config = config;
        ApplyConfig();
        if (!persist) return;
        _dataDir = dataDir ??= AppConfig.Dir;
        Directory.CreateDirectory(dataDir);
        _store = new JobStore(dataDir, readOnly);
        Load();
        if (readOnly) return;
        _saver = new Timer(_ => SaveIfIdle(), null, 2000, 2000);
    }

    public IReadOnlyList<DownloadJob> Jobs { get { lock (_gate) return _jobs.ToArray(); } }
    public DownloadJob? Find(string id) { lock (_gate) return _jobs.FirstOrDefault(j => j.Id == id); }

    /// <summary>Call after changing <see cref="Config"/> so the speed limit takes effect on running downloads.</summary>
    public void ApplyConfig()
    {
        Limiter.BytesPerSecond = (long)Config.SpeedLimitKBps * 1024;
        UpdateAwake();
    }

    void UpdateAwake()
    {
        // set inside the lock: two threads finishing at once must not apply their answers in the opposite order
        lock (_gate) _awake.Wanted = _runs.Count > 0 && Config.KeepAwake;
    }

    /// <summary>True while the system is being held awake for running downloads.</summary>
    public bool KeepingAwake => _awake.Active;

    /// <summary>
    /// Applies a settings change (see <see cref="AppConfig.Apply"/>), saves it to settings.json in this manager's data folder
    /// unless it keeps nothing on disk, and applies the speed limit. Throws on a bad value (config untouched) or a failed save
    /// (the change still holds for this session).
    /// </summary>
    public void ChangeConfig(System.Text.Json.Nodes.JsonObject change)
    {
        Config.Apply(change);
        try { if (_dataDir != null) Config.Save(_dataDir); }
        finally { ApplyConfig(); } // the change is in Config either way, so the running engine follows it
    }

    /// <summary>
    /// Queue a download. Re-adding a URL that is already in the list does not duplicate it: that entry takes the fresh link
    /// (<see cref="Relink"/>, <see cref="RelinkKind.Refresh"/>) and is queued with <paramref name="start"/>; one that is running or
    /// awaits a decision about its source is returned unchanged.
    /// </summary>
    /// <param name="confirmed">The user asked for this download in EDM itself, so it is never held for confirmation (see <see cref="ConfirmStarts"/>).</param>
    public DownloadJob Add(DownloadRequest req, bool start = true, DateTime? createdUtc = null, bool inGroup = false, bool confirmed = false)
    {
        DownloadJob job; bool isNew = false, relinked = false, held = false, paused = false;
        JobStore.Unseal(req); // a finished job's request (redo) still holds the encrypted values from history.jsonl
        lock (_gate)
        {
            var existing = _jobs.FirstOrDefault(j => string.Equals(j.Url, req.Url, StringComparison.Ordinal) && j.State != JobState.Completed);
            if (existing != null) { job = existing; relinked = RelinkLocked(existing, req, RelinkKind.Refresh, start); }
            else
            {
                job = new DownloadJob(req, Config, Limiter);
                if (createdUtc != null) job.CreatedUtc = createdUtc.Value;
                job.Changed += OnChanged;
                _jobs.Add(job); isNew = true;
                held = start && !inGroup && !confirmed && ConfirmStarts;
                if (!start || held) { job.SetStateQuiet(JobState.Paused); paused = true; }
            }
        }
        // raised outside the lock: a listener may take its own lock and read Jobs from another thread
        if (paused) job.Notify();
        _dirty = true;
        Log.Write("job", $"{job.Id} {(isNew ? "added" : relinked ? "re-added, took the fresh link" : "re-added, left as it is (running or awaiting a decision)")}: {Log.Url(req.Url)}{(req.AudioUrl != null ? " + audio" : "")}, start {start}{(held ? ", held for confirmation" : "")}, state {job.State}");
        if (isNew) try { JobAdded?.Invoke(job, inGroup, held); } catch { }
        if (relinked) job.Notify();
        Pump();
        return job;
    }

    /// <summary>
    /// Like <see cref="Add"/> for a download the browser sends. When the URL matches no job but a Failed job whose source changed
    /// (<see cref="DownloadJob.Problem"/>) has the same file name, and the new URL serves the same file (see <see cref="SourceCheck"/>),
    /// that job takes the URL and resumes from its partial (<see cref="Relink"/>, <see cref="RelinkKind.SameFile"/>): same job, same id,
    /// no new entry. Anything else, including a job that started or changed while its check ran, is added as a new job.
    /// </summary>
    public async Task<DownloadJob> AddRelinkingAsync(DownloadRequest req, bool start = true, CancellationToken ct = default)
    {
        List<DownloadJob> candidates;
        lock (_gate)
        {
            if (_jobs.Any(j => string.Equals(j.Url, req.Url, StringComparison.Ordinal) && j.State != JobState.Completed)) candidates = new();
            else
            {
                var name = NameOf(req);
                candidates = name == null ? new() : _jobs.Where(j => j.State == JobState.Failed && j.Problem != SourceProblem.None && !_runs.ContainsKey(j) && HasName(j, name)).ToList();
            }
        }
        foreach (var j in candidates)
        {
            SourceMatch m;
            try { m = await SourceCheck.CompareAsync(j, req, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { continue; } // an unreachable or failing URL: not provably the same file, so a new job
            if (m.Same && Relink(j, req, RelinkKind.SameFile, start)) { Log.Write("job", $"{j.Id} took the new link as the same file and resumes"); return j; }
        }
        return Add(req, start);
    }

    /// <summary>File name a request stands for: the name it carries, else the last segment of its URL path.</summary>
    static string? NameOf(DownloadRequest r)
    {
        if (!string.IsNullOrWhiteSpace(r.FileName)) return r.FileName;
        try { var n = Uri.UnescapeDataString(Path.GetFileName(new Uri(r.Url).AbsolutePath)); return n.Length > 0 ? n : null; }
        catch { return null; }
    }

    internal static bool HasName(DownloadJob j, string name) =>
        (j.FilePath != null && string.Equals(Path.GetFileName(j.FilePath), name, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(j.Request.FileName) && string.Equals(j.Request.FileName, name, StringComparison.OrdinalIgnoreCase))
        || (!string.IsNullOrWhiteSpace(j.Request.FileStem) && string.Equals(Naming.Sanitize(j.Request.FileStem + Naming.Extension(name)), name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Queues the job without asking anything, whatever its <see cref="DownloadJob.Problem"/>. For a job the user acted on in a way that
    /// settles the question; everything else goes through <see cref="ResumeAll"/>, <see cref="ResumeUnattended"/> or
    /// <see cref="ResumeByHandAsync"/>. A job whose run a pause is still ending starts again once that run has ended.
    /// </summary>
    public void Resume(DownloadJob job)
    {
        lock (_gate)
        {
            // the check and the state change are one step: Pump and other callers see either the old state or Queued, never a running job set back to Queued
            if (!_jobs.Contains(job) || _removing.Contains(job) || job.State == JobState.Completed) return;
            if (_runs.TryGetValue(job, out var run))
            {
                if (run.IsCancellationRequested && !_disposed) _restart.Add(job);
                return;
            }
            job.SetStateQuiet(JobState.Queued);
        }
        job.Notify();
        Pump();
    }

    /// <summary>
    /// The rule for resuming without the user deciding: a stopped job resumes unless it has a <see cref="SourceProblem"/>, which
    /// only a resume by hand (<see cref="ResumeByHandAsync"/>) may settle.
    /// </summary>
    public static bool ResumesUnattended(DownloadJob job) => job.State.CanResume() && job.Problem == SourceProblem.None;

    /// <summary>Resumes the job if <see cref="ResumesUnattended"/> allows it. True when it was queued.</summary>
    public bool ResumeUnattended(DownloadJob job)
    {
        if (!ResumesUnattended(job)) return false;
        Resume(job);
        return true;
    }

    /// <summary>"Resume all": resumes each of <paramref name="jobs"/> (every job when null) that <see cref="ResumesUnattended"/> allows. Returns how many were queued.</summary>
    public int ResumeAll(IEnumerable<DownloadJob>? jobs = null)
    {
        int n = 0;
        foreach (var j in (jobs ?? Jobs).ToList()) if (ResumeUnattended(j)) n++;
        return n;
    }

    /// <summary>Jobs whose "file changed" check or question (<see cref="ResumeByHandAsync"/>) is under way. Guarded by <see cref="_gate"/>.</summary>
    readonly HashSet<DownloadJob> _checking = new();

    /// <summary>
    /// The user resumed this job. Without a <see cref="SourceProblem"/> it is queued. With <see cref="SourceProblem.WebPage"/> the user
    /// must find a fresh link (<see cref="ResumeStep.NeedsLink"/>). With <see cref="SourceProblem.FileChanged"/> the server is asked what
    /// it serves now: the same bytes resume the job; a different file is put to <paramref name="confirmStartOver"/> (both files'
    /// details; true = start over, which deletes the partial) and, without one, reported as <see cref="ResumeStep.NeedsStartOver"/>.
    /// A check that could not be made is <see cref="ResumeStep.CheckFailed"/> and changes nothing. A second call for the same job
    /// while one is under way is <see cref="ResumeStep.Nothing"/>. Throws only when <paramref name="ct"/> is canceled.
    /// </summary>
    /// <param name="confirmStartOver">Asks the user; it is called on a pool thread, so a UI marshals to its own.</param>
    public async Task<ResumeResult> ResumeByHandAsync(DownloadJob job, Func<SourceMatch, Task<bool>>? confirmStartOver = null, CancellationToken ct = default)
    {
        if (!job.State.CanResume()) return new(ResumeStep.Nothing);
        switch (job.Problem)
        {
            case SourceProblem.None: Resume(job); return new(ResumeStep.Resumed);
            case SourceProblem.WebPage: return new(ResumeStep.NeedsLink);
        }
        lock (_gate) if (!_checking.Add(job)) return new(ResumeStep.Nothing);
        try
        {
            SourceMatch now;
            try { now = await SourceCheck.CompareAsync(job, job.Request, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e)
            {
                // a check that failed says nothing about the file: never "different", so nothing may be deleted on its account
                return new(ResumeStep.CheckFailed, Error: e.Message);
            }
            if (!AwaitsDecision(job, SourceProblem.FileChanged)) return new(ResumeStep.Nothing); // removed, resumed or changed meanwhile
            if (now.Same) return new(Relink(job, job.Request, RelinkKind.SameFile) ? ResumeStep.Resumed : ResumeStep.Nothing);
            if (confirmStartOver == null) return new(ResumeStep.NeedsStartOver);
            if (!await confirmStartOver(now).ConfigureAwait(false)) return new(ResumeStep.Kept);
            return new(Relink(job, job.Request, RelinkKind.StartOver) ? ResumeStep.StartedOver : ResumeStep.Nothing);
        }
        finally { lock (_gate) _checking.Remove(job); }
    }

    /// <summary>The job is still in the list, not running, and Failed with <paramref name="problem"/>: an answer about that problem still applies.</summary>
    bool AwaitsDecision(DownloadJob job, SourceProblem problem)
    {
        lock (_gate) return _jobs.Contains(job) && !_removing.Contains(job) && !_runs.ContainsKey(job) && job.State == JobState.Failed && job.Problem == problem;
    }

    public void Pause(string id) { if (Find(id) is { } j) Pause(j); }
    public void Pause(DownloadJob job)
    {
        bool paused = false; CancellationTokenSource? run;
        lock (_gate)
        {
            _restart.Remove(job);
            // like Resume: decided and applied under the lock, so Pump cannot start the job in between
            if (!_runs.TryGetValue(job, out run) && job.State == JobState.Queued) { job.SetStateQuiet(JobState.Paused); paused = true; }
        }
        Cancel(run);
        if (paused) job.Notify();
    }

    /// <summary>Change the connection count of a download. A running one is stopped and resumed from its checkpoint with the new count.</summary>
    public void SetConnections(DownloadJob job, int connections)
    {
        job.Request.Connections = AppConfig.Clamp(connections);
        _dirty = true;
        if (job.State is not (JobState.Probing or JobState.Downloading)) return;
        CancellationTokenSource? run;
        // only a job that is still running can restart: a stale entry would turn a later manual pause into a restart
        lock (_gate) { if (_removing.Contains(job) || _disposed || !_runs.TryGetValue(job, out run)) return; _restart.Add(job); }
        Cancel(run);
    }

    /// <summary>
    /// Jobs whose run is being stopped and that start again on their own, ahead of other queued jobs, as soon as it ends:
    /// a new connection count (<see cref="SetConnections"/>), or a <see cref="Resume"/> that came while a pause was still ending the run.
    /// </summary>
    readonly HashSet<DownloadJob> _restart = new();
    DownloadJob? _first;

    /// <summary>Pauses every job of <paramref name="jobs"/> (all jobs when null) that can be paused.</summary>
    public void PauseAll(IEnumerable<DownloadJob>? jobs = null) { foreach (var j in (jobs ?? Jobs).ToList()) if (j.State.CanPause()) Pause(j); }

    /// <summary>
    /// Gives <paramref name="job"/> a fresh <paramref name="link"/>: its URL (and audio URL), and the cookie, referrer, user-agent and
    /// headers it carries, which replace the job's own; the job's <see cref="DownloadJob.Problem"/> is cleared. Checked and applied under
    /// one lock, so no run starts in between. Refused (false, nothing changed) for a job that is gone, being removed, running or Completed;
    /// <see cref="RelinkKind.Refresh"/> also for a job that awaits a decision about its source, <see cref="RelinkKind.SameFile"/> and
    /// <see cref="RelinkKind.StartOver"/> for a job that does not. With <paramref name="start"/> the job is queued.
    /// </summary>
    public bool Relink(DownloadJob job, DownloadRequest link, RelinkKind kind, bool start = true)
    {
        JobStore.Unseal(link);
        lock (_gate) if (!RelinkLocked(job, link, kind, start)) { Log.Write("job", $"{job.Id} refused the new link ({kind}): state {job.State}"); return false; }
        Log.Write("job", $"{job.Id} took a new link ({kind}): {Log.Url(link.Url)}, start {start}");
        _dirty = true;
        job.Notify();
        Pump();
        return true;
    }

    bool RelinkLocked(DownloadJob job, DownloadRequest link, RelinkKind kind, bool start)
    {
        if (!_jobs.Contains(job) || _removing.Contains(job) || _runs.ContainsKey(job) || job.State == JobState.Completed) return false;
        bool awaits = job.State == JobState.Failed && job.Problem != SourceProblem.None;
        if (kind == RelinkKind.Refresh ? job.Problem != SourceProblem.None : !awaits) return false;
        job.TakeLink(link, kind);
        if (start) job.SetStateQuiet(JobState.Queued);
        return true;
    }

    /// <summary>
    /// Offered every link the browser extension sends with "add" before it becomes a download; returning true means the hook took it
    /// (the extension then leaves the browser's own download cancelled). Set by a UI that waits for the user to re-trigger a download.
    /// May be called on any thread.
    /// </summary>
    public Func<DownloadRequest, bool>? CaptureHook { get; set; }

    /// <summary>Whether <paramref name="candidate"/> serves the file the partial of a Failed <paramref name="job"/> belongs to. See <see cref="SourceCheck"/>.</summary>
    public Task<SourceMatch> CompareSourceAsync(DownloadJob job, DownloadRequest candidate, CancellationToken ct = default) =>
        SourceCheck.CompareAsync(job, candidate, ct);

    /// <summary>Remove from the list. With <paramref name="deleteFiles"/> also deletes the partial data (and the finished file if it was completed).</summary>
    public async Task RemoveAsync(string id, bool deleteFiles)
    {
        if (Find(id) is not { } j) return;
        lock (_gate) { _removing.Add(j); _restart.Remove(j); if (ReferenceEquals(_first, j)) _first = null; }
        while (true)
        {
            CancellationTokenSource? run; Task done;
            lock (_gate) { if (!_runs.TryGetValue(j, out run)) break; done = j.Completion; }
            Cancel(run);
            await done.ConfigureAwait(false);
        }
        if (j.State == JobState.Queued) j.SetState(JobState.Paused);
        lock (_gate) { _jobs.Remove(j); _removing.Remove(j); }
        if (deleteFiles)
        {
            if (j.FilePath != null)
            {
                var ws = DownloadWorkspace.Open(j.FilePath);
                if (j.State == JobState.Completed) ws.DeleteAll(); else ws.DeleteTemp();
            }
        }
        _dirty = true;
    }

    /// <summary>
    /// A finished download's file was moved by the user (dragged out of the completion window): the job points at the new
    /// place from now on, and its history record is written again (a later line replaces the earlier one).
    /// </summary>
    public void FileMoved(DownloadJob j, string newPath)
    {
        if (j.State != JobState.Completed || !File.Exists(newPath)) return;
        j.MovedTo(Path.GetFullPath(newPath));
        _store?.Unarchive(j.Id);
        _dirty = true;
    }

    public void ClearFinished(Func<DownloadJob, bool>? only = null)
    {
        lock (_gate) _jobs.RemoveAll(j => j.State == JobState.Completed && (only == null || only(j)));
        _dirty = true;
    }

    // ------------------------------------------------------------- scheduler
    /// <summary>
    /// Runs one job: the job's own phases by default; tests put a fake here. It returns how the run ended and never writes
    /// Queued, Paused, Completed or Failed itself (<see cref="RunOnceAsync"/> applies the end).
    /// </summary>
    internal Func<DownloadJob, CancellationToken, Task<RunEnd>> RunJob { get; set; } = (j, ct) => j.RunPhasesAsync(ct);

    void Pump()
    {
        lock (_gate)
        {
            if (_disposed) return;
            int slots = Config.MaxConcurrentJobs - _runs.Count;
            foreach (var j in _jobs.Where(j => j.State == JobState.Queued && !_runs.ContainsKey(j) && !_removing.Contains(j)).OrderBy(j => ReferenceEquals(j, _first) ? 0 : 1).ThenBy(j => j.CreatedUtc).ToList())
            {
                if (slots-- <= 0) break;
                // the run's token exists from the moment the job counts as running, so a Pause in between reaches it
                var cts = new CancellationTokenSource();
                _runs.Add(j, cts);
                if (ReferenceEquals(j, _first)) _first = null;
                JobStore.Unseal(j.Request); // values restored or set while sealed are plain before anything reads them
                j.Completion = Task.Run(() => RunOnceAsync(j, cts));
            }
        }
        UpdateAwake();
    }

    /// <summary>One run of <paramref name="j"/>; its end is applied under the lock, together with leaving the running set.</summary>
    async Task RunOnceAsync(DownloadJob j, CancellationTokenSource cts)
    {
        RunEnd end;
        try { end = await RunJob(j, cts.Token).ConfigureAwait(false); }
        catch (Exception e) { end = new(JobState.Failed, JobFailure.From(e)); }
        lock (_gate)
        {
            _runs.Remove(j);
            j.Settle(end);
            // a restart (new connection count, or a resume while the pause was still ending) keeps its slot against other queued jobs
            if (_restart.Remove(j) && j.State == JobState.Paused && !_removing.Contains(j) && !_disposed) { _first = j; j.SetStateQuiet(JobState.Queued); }
        }
        cts.Dispose();
        // the path reserved for a new file is needed only while a run may create it; any partial left on disk keeps it taken
        if (j.FilePath != null) DownloadWorkspace.Release(j.FilePath);
        j.Notify();
        _dirty = true; Pump();
    }

    static void Cancel(CancellationTokenSource? run)
    {
        try { run?.Cancel(); } catch (ObjectDisposedException) { } // the run ended meanwhile
    }

    void OnChanged(DownloadJob j)
    {
        // while downloading, progress is saved on a slow cadence; a newly learned file path must not wait for that
        if (j.State != JobState.Downloading || _store?.PathSaved(j) != true) _dirty = true;
        try { JobChanged?.Invoke(j); } catch { }
    }

    // ----------------------------------------------------------- persistence
    /// <summary>Ids of the jobs in <paramref name="dataDir"/>'s jobs.json that were running or queued when it was last saved.</summary>
    public static HashSet<string> ActiveJobIds(string dataDir) => JobStore.ActiveJobIds(dataDir);

    void Load()
    {
        foreach (var r in _store!.Load())
        {
            var j = new DownloadJob(r.Request, Config, Limiter, r.Id);
            // finished jobs keep their values encrypted until redone (Add) or run (Pump): no DPAPI per history entry at startup
            if (r.State != JobState.Completed) JobStore.Unseal(r.Request);
            j.Restore(r);
            _store.Loaded(j);
            j.Changed += OnChanged;
            _jobs.Add(j);
        }
    }

    /// <summary>Timer tick: saves when something changed, and skips the tick when a save is already under way.</summary>
    void SaveIfIdle()
    {
        bool progressDue;
        lock (_gate) progressDue = _runs.Count > 0 && Environment.TickCount64 - _lastSaveTicks >= ProgressSaveMs;
        if (!(_dirty || progressDue) || !Monitor.TryEnter(_store!.SaveLock)) return;
        try { Save(); } finally { Monitor.Exit(_store.SaveLock); }
    }

    /// <summary>Unfinished jobs go to jobs.json (rewritten when something changes); finished ones are appended to history.jsonl, and so are delete markers.</summary>
    public void Save()
    {
        if (_store == null || _store.SaveDisabled) return;
        lock (_store.SaveLock)
        try
        {
            _dirty = false;
            _lastSaveTicks = Environment.TickCount64;
            List<DownloadJob> snap;
            lock (_gate) snap = _jobs.ToList();
            _store.Save(snap);
        }
        catch (Exception e)
        {
            _dirty = true;
            var now = Environment.TickCount64;
            if (_saveErrorLoggedTicks is { } last && now - last < SaveErrorLogMs) return;
            _saveErrorLoggedTicks = now;
            Log.Write("job", $"saving the download list failed, retrying: {Log.Err(e)}");
        }
    }

    /// <summary>Pause everything, wait for the checkpoints to be written, and save the list.</summary>
    public void Dispose()
    {
        _saver?.Dispose();
        List<CancellationTokenSource> runs;
        lock (_gate) { _disposed = true; _restart.Clear(); _first = null; runs = _runs.Values.ToList(); }
        _awake.Dispose();
        foreach (var r in runs) Cancel(r);
        try { Task.WaitAll(Jobs.Select(j => j.Completion).ToArray(), TimeSpan.FromSeconds(10)); } catch { }
        Save();
    }
}
