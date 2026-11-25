namespace EDM.ExternalTools;

/// <summary>
/// Runs every install of ffmpeg, yt-dlp and deno, all three at the same time, in the background, so closing the Settings window
/// does not stop one. <see cref="InstallAsync"/> is the Settings window's Download/Update button. On its own it looks after
/// EDM's own copies (the default source of each tool), shortly after start and then every 8 hours: a missing copy is
/// downloaded, and while <see cref="ToolUpdates.Auto"/> is on, a copy behind the latest release is updated. Either starts only
/// while no download is active and holds still whenever one becomes active until all are done; a missing copy asked for
/// by Save (<see cref="CheckNow"/>) is downloaded at once. A tool that uses a copy from PATH or one the user picked is left alone.
/// </summary>
public sealed class ToolAutoUpdate
{
    static readonly TimeSpan Every = TimeSpan.FromHours(8);

    readonly DownloadManager _mgr;
    readonly CancellationToken _stop;
    /// <summary>The app's stop, for installs started from the Settings window.</summary>
    static CancellationToken _appStop;

    public ToolAutoUpdate(DownloadManager mgr, CancellationToken stop) { _mgr = mgr; _stop = _appStop = stop; }

    // all touched on the UI thread only: tool name -> percent downloaded for each install running now, the installs holding
    // still for the user's downloads, and the last failure of each tool since its last install started
    static readonly Dictionary<string, int> Percents = new();
    static readonly HashSet<string> PausedTools = new();
    static readonly Dictionary<string, string> Errors = new();

    /// <summary>The tool is being installed right now (waiting for idle downloads included).</summary>
    public static bool IsInstalling(string name) => Percents.ContainsKey(name);
    /// <summary>How far the download of a tool being installed is, 0-100.</summary>
    public static int PercentOf(string name) => Percents.GetValueOrDefault(name);
    /// <summary>The tool's background install is holding still until the user's downloads finish.</summary>
    public static bool IsPaused(string name) => PausedTools.Contains(name);
    /// <summary>Why the tool's last install failed, or null; cleared when the next one starts.</summary>
    public static string? ErrorOf(string name) => Errors.GetValueOrDefault(name);

    /// <summary>Raised on the UI thread when a tool starts or finishes installing.</summary>
    public static event Action? InstallingChanged;
    /// <summary>Raised when a percent or a pause changes; may come from a pool thread.</summary>
    public static event Action? ProgressChanged;
    /// <summary>Raised on the UI thread when a Download/Update button's install, or the download of a missing copy, fails: tool name, reason. A failed automatic update is only recorded.</summary>
    public static event Action<string, string>? Failed;

    static readonly SemaphoreSlim Wake = new(0);
    static bool _now;

    /// <summary>Runs a check at once (a missing copy is downloaded right away, updates still wait for downloads to finish), then every 8 hours from then. For Save in the Settings window.</summary>
    public static void CheckNow() { _now = true; Wake.Release(); }

    static void SetInstalling(string name, bool on)
    {
        if (on) { Percents[name] = 0; Errors.Remove(name); }
        else { Percents.Remove(name); PausedTools.Remove(name); }
        InstallingChanged?.Invoke();
    }

    static void Fail(string name, string why, bool notify)
    {
        Errors[name] = why;
        if (notify) Failed?.Invoke(name, why);
    }

    static Progress<double> ProgressOf(string name) => new(f =>
    {
        var percent = (int)(f * 100);
        if (!Percents.TryGetValue(name, out var old) || old == percent) return;
        Percents[name] = percent;
        ProgressChanged?.Invoke();
    });

    static void SetPaused(string name, bool paused)
    {
        if (!(paused ? PausedTools.Add(name) : PausedTools.Remove(name))) return;
        ProgressChanged?.Invoke();
    }

    /// <summary>
    /// Download or update <paramref name="tool"/> for the Settings window; runs until done even when the window closes. Null when
    /// it failed (the reason is in <see cref="ErrorOf"/>), was stopped, or the tool is already being installed. Call on the UI thread.
    /// </summary>
    public static async Task<ToolInstall?> InstallAsync(ManagedTool tool, Action<string> status)
    {
        if (IsInstalling(tool.Name)) return null;
        SetInstalling(tool.Name, true);
        try { return await tool.GetAsync(ProgressOf(tool.Name), status, _appStop); }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex) { Fail(tool.Name, ex.Message, true); return null; }
        finally { SetInstalling(tool.Name, false); }
    }

    DateTime _lastRun = DateTime.MinValue;

    bool Busy() => _mgr.Jobs.Any(j => j.State.IsActive());

    async Task Idle(string name, CancellationToken ct)
    {
        if (!Busy()) return;
        SetPaused(name, true);
        while (Busy()) await Task.Delay(TimeSpan.FromSeconds(5), ct);
        SetPaused(name, false);
    }

    /// <summary>Runs until <c>stop</c>. Call on the UI thread: the results are recorded there.</summary>
    public async void Start()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20), _stop); // let start-up settle first
            while (!_stop.IsCancellationRequested)
            {
                // wall-clock spacing, so time spent asleep or hibernated counts toward the 8 hours
                if (_now || DateTime.UtcNow - _lastRun >= Every)
                {
                    var asked = _now;
                    _now = false;
                    _lastRun = DateTime.UtcNow;
                    await RunOnceAsync(asked);
                }
                await Wake.WaitAsync(TimeSpan.FromMinutes(10), _stop);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <param name="asked">Save asked for this run: a missing copy does not wait for downloads to finish.</param>
    Task RunOnceAsync(bool asked)
    {
        var draft = SettingsDraft.Of(_mgr.Config);
        return Task.WhenAll(new[] { draft.YtDlp, draft.Ffmpeg, draft.Deno }.Where(t => t.Source == ToolSource.Own).Select(t => RunAsync(t, asked)));
    }

    /// <summary>Downloads a missing copy, or updates an existing one that is behind while automatic updates are on.</summary>
    async Task RunAsync(ManagedTool tool, bool asked)
    {
        var missing = tool.Effective == null;
        var wait = !(missing && asked);
        try
        {
            if (!missing && (!ToolUpdates.Current.Auto || !(await tool.CheckAsync(_stop)).Behind)) return;
            if (IsInstalling(tool.Name)) return; // the Settings window is installing it
            SetInstalling(tool.Name, true);
            try
            {
                // a network failure (also a connection that stalled during a long pause) is tried again; anything else
                // (a bad download, the file in use) waits for the next check
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (wait) await Idle(tool.Name, _stop);
                    try
                    {
                        if (wait) ToolInstaller.Gate = ct => Idle(tool.Name, ct); // per async flow, so each tool's download holds still on its own
                        var r = await tool.GetAsync(ProgressOf(tool.Name), _ => { }, _stop);
                        if (!missing && !r.AlreadyNewest)
                        {
                            ToolUpdates.Current.PendingNotices[tool.Name] = DateTime.Today;
                            ToolUpdates.Current.Save();
                        }
                        break;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or IOException and not FileNotFoundException)
                    {
                        if (attempt < 2) await Task.Delay(TimeSpan.FromMinutes(1), _stop);
                        else Fail(tool.Name, ex.Message, missing);
                    }
                    finally { ToolInstaller.Gate = null; }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Fail(tool.Name, ex.Message, missing); } // without its copy the tool does not work: say so
            finally { SetInstalling(tool.Name, false); }
        }
        catch (OperationCanceledException) { }
        catch { } // the check failed: try again at the next one
    }
}
