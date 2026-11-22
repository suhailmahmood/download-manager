using System.Diagnostics;

namespace EDM.Downloads;

/// <summary>How a strategy shows one track on the segment bar: its byte ranges, and optionally the connections it uses.</summary>
sealed record TrackView(Func<SegmentInfo[]> Segments, Func<int>? Connections = null, Func<long>? Bytes = null);

/// <summary>
/// What a transfer strategy (<see cref="SegmentedHttp"/>, HLS, DASH, video+audio pair) sees of the job that runs it.
/// The strategy reports facts: bytes received per track, a track's size, that the stream is live, that it
/// is done downloading. The job turns them into state, speed, fraction and change notifications, and is
/// the only writer of its own fields. A download of one stream is a single <see cref="Track.Video"/> track.
/// </summary>
interface IJobRun
{
    DownloadRequest Request { get; }
    AppConfig Config { get; }
    /// <summary>The job's speed limiter; nested jobs pass it on as their parent so the cap covers all tracks.</summary>
    SpeedLimiter Limiter { get; }
    CancellationToken Token { get; }
    /// <summary>The job's final path as saved from an earlier run, or null.</summary>
    string? FilePath { get; }
    /// <summary>Where this run keeps its files; null until <see cref="Adopt"/>.</summary>
    DownloadWorkspace? Workspace { get; }
    /// <summary>The job's <see cref="DownloadJob.GuardBytes"/>; nested track jobs take it over.</summary>
    long GuardBytes { get; }
    /// <summary>This run trusts a changed validator once (the link was checked to serve the same file); nested track jobs take it over.</summary>
    bool TrustSource { get; }

    /// <summary>Makes <paramref name="ws"/> the run's workspace and its final path the job's file.</summary>
    void Adopt(DownloadWorkspace ws);
    /// <summary>
    /// Enters the Downloading state for a download made of <paramref name="tracks"/> (one track when empty).
    /// Report what a track already has on disk before this call (resumed bytes); it does not count toward speed.
    /// </summary>
    void BeginDownloading(params Track[] tracks);
    /// <summary>
    /// Size of a track; <paramref name="total"/> &lt;= 0 means unknown. An <paramref name="estimate"/> (HLS knows only
    /// how many of its segments are done) steers the fraction but is never shown as the file size.
    /// </summary>
    void SetTotal(Track track, long total, bool estimate = false);
    /// <summary>Bytes the track holds so far (absolute, not a delta). The first value reported for a track is what it had before this run.</summary>
    void Report(Track track, long received);
    /// <summary>The stream is a live recording: no size, no fraction, and Stop ends it keeping the file.</summary>
    void MarkLive();
    /// <summary>Lets the UI draw the track's byte ranges and count its connections; null removes it.</summary>
    void ShowTrack(Track track, TrackView? view);
    /// <summary>All bytes are in; the rest (flush, rename, mux) is the finishing phase.</summary>
    void BeginFinishing();
}

/// <summary>
/// Byte accounting of one run: bytes and size per track, composed into one fraction.
/// Not thread-safe; <see cref="DownloadJob"/> serialises access.
/// </summary>
sealed class JobProgress
{
    sealed class TrackState { public long Received; public long Total = -1; public bool Estimate; public bool Seen; }

    readonly Dictionary<Track, TrackState> _state = new();
    Track[] _tracks = { Track.Video };
    long _baseline;
    double _floor = -1;

    TrackState Of(Track t) { if (!_state.TryGetValue(t, out var s)) _state[t] = s = new TrackState(); return s; }

    public int TrackCount => _tracks.Length;
    public void Declare(IEnumerable<Track> tracks) { var t = tracks.Distinct().ToArray(); if (t.Length > 0) _tracks = t; }

    public void SetTotal(Track t, long total, bool estimate)
    {
        var s = Of(t); s.Total = total > 0 ? total : -1; s.Estimate = estimate && total > 0;
    }

    public void Report(Track t, long received)
    {
        var s = Of(t); received = Math.Max(0, received);
        if (!s.Seen) { s.Seen = true; _baseline += received; }
        s.Received = received;
    }

    public long Received(Track t) => Of(t).Received;
    /// <summary>The track's size when it is known exactly, else -1.</summary>
    public long ExactTotal(Track t) { var s = Of(t); return s.Estimate ? -1 : s.Total; }

    /// <summary>Bytes of all tracks.</summary>
    public long Received() => _tracks.Sum(t => Of(t).Received);
    /// <summary>Bytes received during this run, without what the tracks already had when they were first reported.</summary>
    public long Transferred => Math.Max(0, Received() - _baseline);

    /// <summary>
    /// Fraction done over all tracks, -1 while no track has a size. Byte-weighted: bytes of all tracks over
    /// the sum of their sizes, so a big track counts for more than a small one. A track without a size is
    /// assumed to be as big as the average of the sized ones. While any size is missing or only estimated the
    /// fraction stays below 1, because the real end is not known. Never decreases within a run.
    /// </summary>
    public double Fraction
    {
        get
        {
            double known = 0; int sized = 0; bool exact = true;
            foreach (var t in _tracks)
            {
                var s = Of(t);
                if (s.Total > 0) { known += s.Total; sized++; if (s.Estimate) exact = false; } else exact = false;
            }
            if (sized == 0) return _floor;
            double avg = known / sized, total = 0, got = 0;
            foreach (var t in _tracks)
            {
                var s = Of(t); double size = s.Total > 0 ? s.Total : avg;
                total += size; got += Math.Min(s.Received, size);
            }
            double f = got / total;
            if (!exact) f = Math.Min(f, 0.99);
            // a guessed size (a track not sized yet) must not become the floor: right after a resume a finished audio
            // track alone would read as 50%, and the bar would stand still until the real progress caught up
            if (sized < _tracks.Length) return Math.Max(_floor, f);
            return _floor = Math.Max(_floor, f);
        }
    }

    /// <summary>Bytes of the whole download over all tracks (an unsized track counts as the average of the sized ones), -1 while no track has a size.</summary>
    public long ExpectedTotal
    {
        get
        {
            double known = 0; int sized = 0;
            foreach (var t in _tracks) { var s = Of(t); if (s.Total > 0) { known += s.Total; sized++; } }
            if (sized == 0) return -1;
            return (long)(known + (_tracks.Length - sized) * (known / sized));
        }
    }
}

/// <summary>
/// Speed shown to the user: the average rate over a sliding window of the last few seconds, then lightly eased.
/// Bytes arrive in bursts (socket buffers, the limiter's slices, HLS segments landing whole), so the rate of a single
/// half-second sample jumps around; over a window the bursts even out. The window is shorter right after the start, so
/// the first figure shows up at once instead of climbing from zero.
/// </summary>
sealed class SpeedMeter
{
    const double Window = 4; // seconds
    readonly Queue<(double T, long Bytes)> _samples = new();
    double _now, _shown;

    /// <summary>Feeds the bytes received so far and the seconds since the previous sample; returns bytes/s.</summary>
    public double Sample(long transferred, double seconds)
    {
        if (_samples.Count == 0) _samples.Enqueue((0, 0));
        _now += Math.Max(0.001, seconds);
        _samples.Enqueue((_now, transferred));
        while (_samples.Count > 2 && _now - _samples.Peek().T > Window) _samples.Dequeue();
        var (t0, b0) = _samples.Peek();
        double rate = Math.Max(0, transferred - b0) / Math.Max(0.001, _now - t0);
        // a stop shows at once rather than easing down over the window
        _shown = rate == 0 || _shown == 0 ? rate : _shown * 0.5 + rate * 0.5;
        return _shown;
    }
}

/// <summary>A byte range of a file on the segment bar: from <see cref="Start"/> to <see cref="End"/>, done up to <see cref="Pos"/>, <see cref="Active"/> while a connection fetches it.</summary>
public readonly record struct SegmentInfo(long Start, long Pos, long End, bool Active);

public readonly record struct SegmentMapSnapshot(SegmentInfo[] Segments, long Total);

public sealed partial class DownloadJob
{
    /// <summary>The <see cref="IJobRun"/> of one attempt: owns the progress accounting and the speed sampler, and writes the job's fields.</summary>
    sealed class Run : IJobRun, IDisposable
    {
        static readonly TimeSpan SampleEvery = TimeSpan.FromMilliseconds(500);

        readonly DownloadJob _job;
        readonly object _gate = new();
        readonly JobProgress _progress = new();
        readonly SpeedMeter _meter = new();
        readonly Dictionary<Track, TrackView> _views = new();
        CancellationTokenSource? _samplerCts;
        Task _sampler = Task.CompletedTask;

        public Run(DownloadJob job, CancellationToken ct) { _job = job; Token = ct; }

        public DownloadRequest Request => _job.Request;
        public AppConfig Config => _job._cfg;
        public SpeedLimiter Limiter => _job._limiter;
        public CancellationToken Token { get; }
        public string? FilePath => _job.FilePath;
        public DownloadWorkspace? Workspace { get; private set; }
        public long GuardBytes => _job.GuardBytes;
        public bool TrustSource => _job.TrustSource;

        public void Adopt(DownloadWorkspace ws)
        {
            Workspace = ws;
            var changed = _job.FilePath != ws.FinalPath;
            _job.FilePath = ws.FinalPath;
            if (changed) _job.Notify(); // the manager saves a newly learned path right away: resuming relies on it
        }

        public void BeginDownloading(params Track[] tracks)
        {
            lock (_gate) _progress.Declare(tracks);
            StartSampler();
            _job.SetState(JobState.Downloading);
        }

        /// <summary>Notifies only when the job's size or expected size changed, or its fraction became known; the sampler covers the rest.</summary>
        public void SetTotal(Track track, long total, bool estimate = false)
        {
            bool changed;
            lock (_gate)
            {
                long oldTotal = _job.Total, oldExpected = _job.ExpectedTotal; bool hadFraction = _job.Fraction >= 0;
                _progress.SetTotal(track, total, estimate);
                // the file size is shown only for a single exactly-sized stream
                if (!estimate && _progress.TrackCount == 1) _job.Total = total;
                Apply();
                changed = _job.Total != oldTotal || _job.ExpectedTotal != oldExpected || (_job.Fraction >= 0) != hadFraction;
            }
            if (changed) _job.Notify();
        }

        public void Report(Track track, long received)
        {
            lock (_gate) { _progress.Report(track, received); Apply(); }
        }

        void Apply()
        {
            _job.Downloaded = _progress.Received();
            var f = _progress.Fraction;
            if (f >= 0) _job.Fraction = f;
            _job.ExpectedTotal = _progress.ExpectedTotal;
        }

        public void MarkLive() { _job.IsLive = true; _job.Notify(); }

        public void ShowTrack(Track track, TrackView? view)
        {
            lock (_gate) { if (view == null) _views.Remove(track); else _views[track] = view; }
        }

        public void BeginFinishing()
        {
            StopSampler();
            lock (_gate) { _job.Speed = 0; _job.Fraction = 1; }
            _job.SetState(JobState.Finalizing);
        }

        /// <summary>Connections of the tracks' own downloads (nested jobs).</summary>
        public int Connections()
        {
            TrackView[] views; lock (_gate) views = _views.Values.ToArray();
            return views.Sum(v => v.Connections?.Invoke() ?? 0);
        }

        /// <summary>Bytes of all tracks right now, read from the tracks' own downloads, which are ahead of what they have reported.</summary>
        public long LiveBytes()
        {
            KeyValuePair<Track, TrackView>[] views; long total;
            lock (_gate) { views = _views.ToArray(); total = _progress.Received(); }
            foreach (var (t, v) in views)
            {
                if (v.Bytes == null) continue;
                long reported; lock (_gate) reported = _progress.Received(t);
                total += Math.Max(0, v.Bytes() - reported);
            }
            return total;
        }

        /// <summary>Tracks shown on the bar that are not complete yet; at least 1.</summary>
        public int RunningTracks()
        {
            lock (_gate)
            {
                if (_views.Count == 0) return 1;
                int n = _views.Keys.Count(t => { long total = _progress.ExactTotal(t); return total <= 0 || _progress.Received(t) < total; });
                return Math.Max(1, n);
            }
        }

        /// <summary>The tracks laid end to end on one bar, each as wide as its exact size.</summary>
        public SegmentMapSnapshot Map()
        {
            (Track, TrackView, long, long)[] tracks;
            lock (_gate)
                tracks = _views.OrderBy(kv => kv.Key)
                    .Select(kv => (kv.Key, kv.Value, _progress.ExactTotal(kv.Key), _progress.Received(kv.Key))).ToArray();
            var all = new List<SegmentInfo>(); long off = 0;
            foreach (var (_, view, total, received) in tracks)
            {
                if (total <= 0) continue;
                var segs = view.Segments();
                if (segs.Length == 0 && received >= total) segs = new[] { new SegmentInfo(0, total, total, false) };
                foreach (var s in segs) all.Add(new SegmentInfo(off + s.Start, off + s.Pos, off + s.End, s.Active));
                off += total;
            }
            return new SegmentMapSnapshot(all.ToArray(), off > 0 ? off : _job.Total);
        }

        void StartSampler()
        {
            if (_samplerCts != null) return;
            _samplerCts = new CancellationTokenSource();
            var c = _samplerCts.Token;
            _sampler = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                while (!c.IsCancellationRequested)
                {
                    try { await Task.Delay(SampleEvery, c).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                    double dt = sw.Elapsed.TotalSeconds; sw.Restart();
                    long transferred; lock (_gate) transferred = _progress.Transferred;
                    _job.Speed = _meter.Sample(transferred, dt);
                    _job.Notify();
                }
            }, CancellationToken.None);
        }

        void StopSampler()
        {
            var cts = _samplerCts; if (cts == null) return;
            cts.Cancel();
            try { _sampler.GetAwaiter().GetResult(); } catch { }
            cts.Dispose(); _samplerCts = null;
        }

        public void Dispose() => StopSampler();
    }
}
