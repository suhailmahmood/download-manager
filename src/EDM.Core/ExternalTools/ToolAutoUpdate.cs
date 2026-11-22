namespace EDM.ExternalTools;

/// <summary>
/// Keeps EDM's own copies of ffmpeg, yt-dlp and deno current while <see cref="ToolUpdates.Auto"/> is on. Checks shortly after
/// start and then every 8 hours. A tool that uses a copy from PATH or one the user picked is left alone. An update starts only while no download is active, and holds still whenever one becomes active until all are done.
/// </summary>
public sealed class ToolAutoUpdate(DownloadManager mgr, CancellationToken stop)
{
    static readonly TimeSpan Every = TimeSpan.FromHours(8);

    /// <summary>The tool being updated right now (waiting for idle downloads included), or null. Changes on the UI thread.</summary>
    public static string? Installing { get; private set; }
    /// <summary>Raised on the UI thread when <see cref="Installing"/> changes.</summary>
    public static event Action? InstallingChanged;

    static readonly SemaphoreSlim Wake = new(0);
    static bool _now;

    /// <summary>Checks at once (still waiting for downloads to finish), then every 8 hours from then. For the toggle being turned on.</summary>
    public static void CheckNow() { _now = true; Wake.Release(); }

    static void SetInstalling(string? name) { Installing = name; Percent = 0; Paused = false; InstallingChanged?.Invoke(); }

    /// <summary>How far the download of <see cref="Installing"/> is, 0-100.</summary>
    public static int Percent { get; private set; }
    /// <summary>The update is holding still until the user's downloads finish.</summary>
    public static bool Paused { get; private set; }
    /// <summary>Raised when <see cref="Percent"/> or <see cref="Paused"/> changes; may come from a pool thread.</summary>
    public static event Action? ProgressChanged;

    static void SetProgress(int percent, bool paused)
    {
        if (percent == Percent && paused == Paused) return;
        Percent = percent; Paused = paused;
        ProgressChanged?.Invoke();
    }
    DateTime _lastRun = DateTime.MinValue;

    bool Busy() => mgr.Jobs.Any(j => j.State.IsActive());

    async Task Idle(CancellationToken ct)
    {
        if (!Busy()) return;
        SetProgress(Percent, true);
        while (Busy()) await Task.Delay(TimeSpan.FromSeconds(5), ct);
        SetProgress(Percent, false);
    }

    /// <summary>Runs until <c>stop</c>. Call on the UI thread: the results are recorded there.</summary>
    public async void Start()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), stop); // let start-up settle first
            while (!stop.IsCancellationRequested)
            {
                // wall-clock spacing, so time spent asleep or hibernated counts toward the 8 hours
                if (_now || DateTime.UtcNow - _lastRun >= Every)
                {
                    _now = false;
                    _lastRun = DateTime.UtcNow;
                    if (ToolUpdates.Current.Auto == true) await RunOnceAsync();
                }
                await Wake.WaitAsync(TimeSpan.FromMinutes(10), stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task RunOnceAsync()
    {
        var draft = SettingsDraft.Of(mgr.Config);
        foreach (var tool in new[] { draft.YtDlp, draft.Ffmpeg, draft.Deno })
        {
            if (stop.IsCancellationRequested || ToolUpdates.Current.Auto != true) return;
            if (tool.Source != ToolSource.Own || tool.Effective == null) continue;
            try
            {
                if (!(await tool.CheckAsync(stop)).Behind) continue;
                // a network failure (also a connection that stalled during a long pause) is tried again once downloads are idle;
                // anything else (a bad download, the file in use) waits for the next check
                SetInstalling(tool.Name);
                try
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        await Idle(stop);
                        try
                        {
                            ToolInstaller.Gate = Idle;
                            var r = await tool.GetAsync(new Progress<double>(f => SetProgress((int)(f * 100), Paused)), _ => { }, stop);
                            if (!r.AlreadyNewest)
                            {
                                ToolUpdates.Current.PendingNotices[tool.Name] = DateTime.Today;
                                ToolUpdates.Current.Save();
                            }
                            break;
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException and not FileNotFoundException)
                        { if (attempt < 2) await Task.Delay(TimeSpan.FromMinutes(1), stop); }
                        finally { ToolInstaller.Gate = null; }
                    }
                }
                finally { SetInstalling(null); }
            }
            catch (OperationCanceledException) { return; }
            catch { } // offline or release lookup failed: try again at the next check
        }
    }
}
