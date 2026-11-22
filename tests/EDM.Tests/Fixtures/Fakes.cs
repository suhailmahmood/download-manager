// Stand-ins the tests hand to production code in place of a real job run, yt-dlp, list row or caller, and small helpers for checks.

/// <summary>An <see cref="IJobRun"/> that records what a strategy tells it and composes the fraction the way the job does.</summary>
sealed class RecordingRun : IJobRun
{
    readonly JobProgress _progress = new();
    public RecordingRun(DownloadRequest rq, AppConfig cfg) { Request = rq; Config = cfg; }

    public List<string> Calls { get; } = new();
    public List<long> Received { get; } = new();
    public List<double> Fractions { get; } = new();
    public List<(Track track, long total, bool estimate)> Totals { get; } = new();

    public DownloadRequest Request { get; }
    public AppConfig Config { get; }
    public SpeedLimiter Limiter { get; } = new();
    public CancellationToken Token => CancellationToken.None;
    /// <summary>Settable so a test can stand for a job that already has its final path.</summary>
    public string? FilePath { get; set; }
    public DownloadWorkspace? Workspace { get; private set; }
    public long GuardBytes => 250L * 1024 * 1024;
    public bool TrustSource => false;

    public void Adopt(DownloadWorkspace ws) { Workspace = ws; FilePath = ws.FinalPath; Calls.Add("Adopt"); }
    public void BeginDownloading(params Track[] tracks) { _progress.Declare(tracks); Calls.Add("BeginDownloading " + string.Join(",", tracks)); }
    public void SetTotal(Track track, long total, bool estimate = false) { _progress.SetTotal(track, total, estimate); if (total > 0) Totals.Add((track, total, estimate)); Calls.Add($"SetTotal {track}"); Record(); }
    public void Report(Track track, long received) { _progress.Report(track, received); Received.Add(received); Calls.Add($"Report {track}"); Record(); }
    public void MarkLive() => Calls.Add("MarkLive");
    public void ShowTrack(Track track, TrackView? view) => Calls.Add($"ShowTrack {track}");
    public void BeginFinishing() => Calls.Add("BeginFinishing");
    void Record() { var f = _progress.Fraction; if (f >= 0) Fractions.Add(f); }
}

/// <summary>yt-dlp that answers with canned output: records each run and the cookies it was given, can wait for a gate, take a while, or hang until canceled.</summary>
sealed class FakeYtDlp : IYtDlp
{
    /// <summary><see cref="Cookies"/>: the cookies file's content when one was passed (read during the run: the file may be temporary).</summary>
    public record Call(string Url, string? CookiesFile, string? Cookies);
    readonly List<Call> _calls = new();
    public List<Call> Calls { get { lock (_calls) return _calls.ToList(); } }
    /// <summary>The run's result from the page URL and the cookies' content (null: anonymous).</summary>
    public Func<string, string?, YtDlpRun> Answer { get; set; } = (_, _) => Ok();
    public bool Hang { get; set; }
    public TimeSpan Delay { get; set; }
    public TaskCompletionSource? Gate { get; set; }
    public int Canceled;
    public int VersionCalls;

    public const string Json = """{"title":"fake title","duration":10,"formats":[{"format_id":"18","url":"http://media.invalid/v.mp4","ext":"mp4","vcodec":"avc1.42001E","acodec":"mp4a.40.2","height":360,"tbr":500}]}""";
    public static YtDlpRun Ok(string json = Json) => new(0, json, "", true);
    public static YtDlpRun Fail(string stderr, bool js = true) => new(1, "", stderr, js);

    public async Task<YtDlpRun> RunAsync(string pageUrl, string? cookiesFile, CancellationToken ct)
    {
        var cookies = cookiesFile != null ? File.ReadAllText(cookiesFile) : null;
        lock (_calls) _calls.Add(new Call(pageUrl, cookiesFile, cookies));
        try
        {
            if (Hang) await Task.Delay(Timeout.Infinite, ct);
            if (Delay > TimeSpan.Zero) await Task.Delay(Delay, ct);
            if (Gate != null) await Gate.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) { Interlocked.Increment(ref Canceled); throw; }
        return Answer(pageUrl, cookies);
    }

    public Task<string?> VersionAsync(CancellationToken ct) { Interlocked.Increment(ref VersionCalls); return Task.FromResult<string?>("2020.01.01"); }
}

/// <summary>Runs a job outside a manager with a token the test can cancel, the way the CLI does.</summary>
static class TestRuns
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DownloadJob, CancellationTokenSource> Runs = new();

    public static Task Start(this DownloadJob j)
    {
        var cts = new CancellationTokenSource();
        Runs.AddOrUpdate(j, cts);
        return j.RunAsync(cts.Token);
    }

    public static void Stop(this DownloadJob j) { if (Runs.TryGetValue(j, out var cts)) cts.Cancel(); }
}

/// <summary>A list row for the tests that exercise <see cref="DownloadList"/> without a view model.</summary>
sealed record JobRow(DownloadJob Job, string Name, int Seq) : IListRow
{
    public static List<JobRow> Of(IEnumerable<DownloadJob> jobs) => jobs.Select((j, i) => new JobRow(j, JobText.Name(j), i)).ToList();
}

static class DownloadListTestExtensions
{
    /// <summary>The rows that show, in order.</summary>
    public static List<T> Rows<T>(this DownloadList list, IEnumerable<T> rows) where T : IListRow
    {
        var shown = rows.Where(r => list.Matches(r)).ToList();
        var order = list.Order;
        shown.Sort((a, b) => order.Compare(a, b));
        return shown;
    }
}

static class Wcag
{
    /// <summary>WCAG contrast ratio of two colors, 1 to 21.</summary>
    public static double Contrast(Rgb a, Rgb b)
    {
        double la = ThemeResolver.Luminance(a), lb = ThemeResolver.Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }
}
