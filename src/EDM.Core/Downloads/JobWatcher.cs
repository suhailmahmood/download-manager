namespace EDM.Downloads;

/// <summary>What to do once every download that was running has finished.</summary>
public enum AfterDoneAction { None, Exit, Sleep, Hibernate, Shutdown }

/// <summary>A download that is not part of a batch completed.</summary>
public sealed record JobCompleted(DownloadJob Job, string Name);

/// <summary>A download that is not part of a batch failed with a reason.</summary>
public sealed record JobFailed(DownloadJob Job, string Name, string Error);

/// <summary>The last link of a batch ended, completed or failed. Jobs are the links that completed and have a file.</summary>
public sealed record BatchFinished(string BatchId, string Name, int Completed, int Failed, IReadOnlyList<DownloadJob> Jobs)
{
    public string Summary => $"{Name}: {Completed} completed" + (Failed > 0 ? $", {Failed} failed" : "");
}

/// <summary>The server refused a download with 401: the user is to be asked for a login, which is then set on the job's request header.</summary>
public sealed record LoginNeeded(DownloadJob Job);

/// <summary>Every download that was running ended and at least one completed: run <see cref="Action"/>.</summary>
public sealed record AllDone(AfterDoneAction Action);

/// <summary>
/// Turns the stream of job changes into the few things a user is told about, and owns the rules for when each one
/// happens. It knows nothing about windows, balloons or the system: the GUI subscribes and presents. Pure of time and
/// threads: the owner feeds it <see cref="JobChanged"/> (from <see cref="DownloadManager.JobChanged"/>) and calls
/// <see cref="Tick"/> once per second; events are raised on whichever thread called.
/// </summary>
/// <remarks>
/// Rules:
/// - A download outside a batch is reported when it completes, or fails with a reason.
/// - A batch is reported once, when its last link ends and none is active or paused. A link that is resumed
///   afterwards re-arms the batch, so it is reported again when it ends. Links of a batch are never reported singly.
/// - A download that fails with 401 (<see cref="JobFailure.NeedsLogin"/>) asks for a login (once per entry into Failed). Outside a
///   batch it is not reported otherwise; in a batch it still counts as a failed link, so the batch is reported when it ends.
/// - Only changes of state seen this session count: the first change seen of a job (one restored from disk whose speed limit
///   was changed, say) is its starting point, not a transition, so a job finished in an earlier session is never reported.
/// - "When all done": <see cref="Arm"/> starts watching. Jobs seen active at a tick are the armed ones. Once none is
///   active, a paused armed job waits; otherwise, if none of them completed the action is cancelled
///   (<see cref="AllDoneCanceled"/>), else <see cref="AllDone"/> is raised once and the watch ends.
/// </remarks>
public sealed class JobWatcher
{
    readonly Func<IReadOnlyList<DownloadJob>> _jobs;
    readonly object _gate = new();
    readonly Dictionary<string, JobState> _last = new();
    readonly HashSet<string> _batchDone = new();
    readonly HashSet<string> _armed = new();
    AfterDoneAction _after;
    bool _sawActive;

    public JobWatcher(Func<IReadOnlyList<DownloadJob>> jobs) => _jobs = jobs;

    public event Action<JobCompleted>? JobCompleted;
    public event Action<JobFailed>? JobFailed;
    public event Action<BatchFinished>? BatchFinished;
    public event Action<LoginNeeded>? LoginNeeded;
    public event Action<AllDone>? AllDone;
    public event Action? AllDoneCanceled;

    /// <summary>The armed "when all done" action, None when nothing is armed.</summary>
    public AfterDoneAction Pending { get { lock (_gate) return _after; } }

    /// <summary>Start (or with None, stop) watching for "all done". Replaces any earlier arming.</summary>
    public void Arm(AfterDoneAction action)
    {
        lock (_gate) { _after = action; _sawActive = false; _armed.Clear(); }
    }

    /// <summary>Feed one job change (any state, progress or settings change; only state changes matter).</summary>
    public void JobChanged(DownloadJob j)
    {
        Action? raise = null, login = null;
        var s = j.State;
        // the list is read before taking the lock: the manager raises changes on threads that may hold its own lock around Jobs
        var list = j.Request.BatchId != null && s.IsFinished() ? _jobs() : null;
        lock (_gate)
        {
            bool seen = _last.TryGetValue(j.Id, out var prev);
            _last[j.Id] = s;
            if (!seen || prev == s) return;

            bool needsLogin = s == JobState.Failed && j.Failure is { NeedsLogin: true };
            if (needsLogin) login = () => LoginNeeded?.Invoke(new LoginNeeded(j));
            if (j.Request.BatchId is { } bid)
            {
                if (s.IsActive()) _batchDone.Remove(bid);
                else if (s.IsFinished())
                {
                    var all = list!.Where(x => x.Request.BatchId == bid).ToList();
                    if (all.All(x => x.State.IsFinished()) && _batchDone.Add(bid))
                    {
                        var ok = all.Count(x => x.State == JobState.Completed);
                        var files = all.Where(x => x.State == JobState.Completed && x.FilePath != null).ToList();
                        var e = new BatchFinished(bid, j.Request.BatchName ?? "", ok, all.Count - ok, files);
                        raise = () => BatchFinished?.Invoke(e);
                    }
                }
            }
            else if (!needsLogin)
            {
                var name = j.FilePath != null ? Path.GetFileName(j.FilePath) : j.Url;
                if (s == JobState.Completed) raise = () => JobCompleted?.Invoke(new JobCompleted(j, name));
                else if (s == JobState.Failed && !string.IsNullOrEmpty(j.Error)) raise = () => JobFailed?.Invoke(new JobFailed(j, name, j.Error!));
            }
        }
        login?.Invoke();
        raise?.Invoke();
    }

    /// <summary>Once per second: advance the "when all done" rule.</summary>
    public void Tick()
    {
        Action? raise = null;
        if (Pending == AfterDoneAction.None) return;
        var jobs = _jobs(); // read before taking the lock, like in JobChanged
        lock (_gate)
        {
            if (_after == AfterDoneAction.None) return;
            var busy = jobs.Where(j => j.State.IsActive()).ToList();
            if (busy.Count > 0) { _sawActive = true; foreach (var b in busy) _armed.Add(b.Id); return; }
            if (!_sawActive) return;
            var mine = jobs.Where(x => _armed.Contains(x.Id)).ToList();
            // a pause is not "done": wait for the user to resume (or remove) the paused ones
            if (mine.Any(x => x.State == JobState.Paused)) return;
            var act = _after;
            _after = AfterDoneAction.None; _sawActive = false; _armed.Clear();
            // nothing finished (all failed or removed): disarm without any system action
            raise = mine.Any(x => x.State == JobState.Completed) ? () => AllDone?.Invoke(new AllDone(act)) : () => AllDoneCanceled?.Invoke();
        }
        raise?.Invoke();
    }
}
