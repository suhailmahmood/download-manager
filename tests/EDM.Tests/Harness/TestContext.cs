/// <summary>
/// What one test group runs with: its checks and output lines (printed as one block when the group ends), its own temp
/// folder and, on request, its own <see cref="TestServer"/>. <see cref="Check"/> may be called from any thread.
/// </summary>
sealed class TestContext : IAsyncDisposable
{
    /// <summary>Temp folder of this run; each group works in a subfolder.</summary>
    public static readonly string RunRoot = Path.Combine(Path.GetTempPath(), "edm-tests-" + Guid.NewGuid().ToString("N")[..6]);
    /// <summary>Unique to this run, for pipe and mutex names, so runs in parallel (e.g. from several worktrees) do not collide.</summary>
    public static readonly string RunTag = RunRoot[^6..];

    readonly object _gate = new();
    readonly List<string> _lines = new();
    readonly List<string> _failed = new();
    Task<TestServer>? _server;

    public TestContext(int index)
    {
        Root = Path.Combine(RunRoot, "g" + index.ToString("D2"));
        Directory.CreateDirectory(Root);
    }

    /// <summary>This group's temp folder.</summary>
    public string Root { get; }
    public int Passed { get; private set; }
    public int Skipped { get; private set; }
    public IReadOnlyList<string> Failed { get { lock (_gate) return _failed.ToList(); } }
    public IReadOnlyList<string> Lines { get { lock (_gate) return _lines.ToList(); } }

    public void Check(string name, bool ok, string? detail = "")
    {
        lock (_gate)
        {
            _lines.Add($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}");
            if (ok) Passed++; else _failed.Add(name);
        }
    }

    /// <summary>Checks that cannot run here, with the reason.</summary>
    public void Skip(string what) { lock (_gate) { _lines.Add($"SKIP  {what}"); Skipped++; } }

    /// <summary>A new folder <paramref name="sub"/> in this group's temp folder.</summary>
    public string Dir(string sub) { var d = Path.Combine(Root, sub); Directory.CreateDirectory(d); return d; }

    public AppConfig Cfg(string dir) => new() { DownloadDir = dir, FfmpegPath = Media.Ffmpeg ?? "" };

    /// <summary>Waits for the <see cref="Media"/> files; false, with <paramref name="what"/> reported as skipped, when there is no ffmpeg to make them.</summary>
    public async Task<bool> MediaAsync(string what)
    {
        if (Media.Ffmpeg == null) { Skip($"{what}: no ffmpeg (set EDM_TEST_FFMPEG)"); return false; }
        await Media.ReadyAsync();
        return true;
    }

    /// <summary>This group's server, started on first use and stopped when the group ends.</summary>
    public Task<TestServer> ServerAsync() { lock (_gate) return _server ??= TestServer.StartAsync(); }

    /// <summary>Downloads <paramref name="url"/> with <paramref name="n"/> connections into folder <paramref name="sub"/>; returns the job and the seconds it took.</summary>
    public async Task<(DownloadJob job, double secs)> Run(string url, int n, string sub, AppConfig? cfg = null, SpeedLimiter? lim = null)
    {
        var dir = Dir(sub);
        var job = new DownloadJob(new DownloadRequest { Url = url, OutputDir = dir, Connections = n }, cfg ?? Cfg(dir), lim);
        var sw = Stopwatch.StartNew();
        await job.RunAsync();
        return (job, sw.Elapsed.TotalSeconds);
    }

    public async ValueTask DisposeAsync()
    {
        if (_server != null) try { await (await _server).DisposeAsync(); } catch { }
    }
}
