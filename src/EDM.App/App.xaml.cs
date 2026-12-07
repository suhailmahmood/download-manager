using System.Globalization;
using System.Windows;
using System.Windows.Markup;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace EDM.App;

public partial class App : Application, IAppShell
{
    // a property, not a field: it must not read EDM_INSTANCE before OnStartup has checked it
    static EngineHost Engine => EngineHost.Current;

    Mutex? _appMutex;
    EventWaitHandle? _showEvent;
    EngineSession? _session;
    DownloadManager? _mgr;
    CancellationTokenSource _cts = new();
    MainWindow? _main;
    WinForms.NotifyIcon? _tray;
    System.Drawing.Icon? _trayIcon;
    internal IReadOnlyList<TrayMenu.Item> TrayItems => _mgr == null ? [] : TrayMenuItems(); // for UiCommands (dev-only)

    public App()
    {
        _watcher = new JobWatcher(() => _mgr?.Jobs ?? Array.Empty<DownloadJob>());
        WireWatcher();
        CatchUnhandled();
    }

    // ------------------------------------------------------------ errors nothing else caught
    bool _reportingError;
    DateTime _errorShownUtc;

    /// <summary>
    /// An exception no handler caught is written to the log instead of ending the app. One on the UI thread is also shown, at
    /// most one dialog at a time and none within a few seconds of the last, so a failing timer cannot stack dialogs or loop.
    /// </summary>
    void CatchUnhandled()
    {
        DispatcherUnhandledException += (_, e) =>
        {
            e.Handled = true;
            global::EDM.Diagnostics.Log.Write("error", "unhandled on the UI thread: " + e.Exception);
            if (_reportingError || _exiting || DateTime.UtcNow - _errorShownUtc < TimeSpan.FromSeconds(5)) return;
            _reportingError = true;
            try { DialogWindow.Info(null, "Something went wrong", $"EDM ran into an unexpected error and kept running:\n{e.Exception.GetBaseException().Message}"); }
            catch (Exception ex) { global::EDM.Diagnostics.Log.Write("error", "the error dialog failed: " + ex); }
            finally { _reportingError = false; _errorShownUtc = DateTime.UtcNow; }
        };
        // a pool thread's exception still ends the process; the log keeps what happened
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            global::EDM.Diagnostics.Log.Write("error", "unhandled" + (e.IsTerminating ? ", EDM is closing: " : ": ") + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            global::EDM.Diagnostics.Log.Write("error", "unobserved task: " + e.Exception);
            e.SetObserved();
        };
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        SmoothScroll.Install();
        // The UI is English only: numbers, dates and sizes always format the US way, whatever the Windows region is.
        var us = CultureInfo.GetCultureInfo("en-US");
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = us;
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = us;
        FrameworkElement.LanguageProperty.OverrideMetadata(typeof(FrameworkElement), new FrameworkPropertyMetadata(XmlLanguage.GetLanguage("en-US")));
        var args = e.Args;
        if (Instance.InvalidValue() is { } badInstance)
        {
            // a WinExe has no console: say it in a dialog, and never fall back to the real instance
            DialogWindow.Info(null, "Invalid EDM_INSTANCE", $"'{badInstance}' is not a valid instance name. Use lowercase letters, digits and underscore only.");
            Shutdown(2);
            return;
        }

        _appMutex = new Mutex(true, Engine.AppMutexName, out bool first);
        if (!first)
        {
            try { EventWaitHandle.OpenExisting(Engine.ShowEventName).Set(); } catch { }
            Shutdown();
            return;
        }
        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, Engine.ShowEventName);
        new Thread(() =>
        {
            while (_showEvent.WaitOne()) { if (_cts.IsCancellationRequested) return; Dispatcher.BeginInvoke(ShowMain); }
        }) { IsBackground = true }.Start();

        ToolInstaller.Prewarm();
        bool firstRun = !SettingsFile.Exists;
        UiSettings.Current = UiSettings.Load();
        ThemeService.Init();
        if (firstRun) // "Start EDM with Windows" is on by default
            try { WinStartup.Set(true); }
            catch (Exception ex) { DialogWindow.Info(null, "Could not start EDM with Windows", $"EDM could not add itself to the programs Windows starts at sign-in:\n{ex.Message}"); }
        WinStartup.Refresh();
        // the extension can only reach EDM through a registered edm.exe: fix a missing or stale registration (e.g. after a move)
        _ = Task.Run(() => { try { if (BrowserHost.FindCli() is { } cli) BrowserHost.RegisterIfBroken(cli); } catch { } });
        // a headless engine may be running: ask it to leave, waiting without blocking the UI thread.
        // OnStartup is async void, so an exception here would end the process with no message: report it instead.
        try { _session = await EngineSession.TakeOverAsync(Engine, AppConfig.Load(), TimeSpan.FromSeconds(30)); }
        catch (Exception ex)
        {
            DialogWindow.Info(null, "EDM could not start", $"EDM could not take over the download engine:\n{ex.Message}");
            Shutdown(1);
            return;
        }
        _mgr = _session.Manager;
        _mgr.JobChanged += _watcher.JobChanged;
        _mgr.ConfirmStarts = UiSettings.Current.ConfirmStart;
        _mgr.JobAdded += (j, inGroup, held) =>
        {
            if (held) Dispatcher.BeginInvoke(() => ConfirmStart(j));
            // a small file can be done before this runs: the completion window already covers it
            else if (UiSettings.Current.ShowProgressWindow && !inGroup) Dispatcher.BeginInvoke(() => { if (j.State != JobState.Completed) ShowProgress(j); });
        };
        _ = _session.Start(new IpcServer(_mgr) { OnShow = () => Dispatcher.BeginInvoke(ShowMain), OnShutdown = () => Dispatcher.BeginInvoke(ExitApp) }, _cts.Token);

        _main = new MainWindow(_mgr, this);
        BuildTray();
        new ToolAutoUpdate(_mgr, _cts.Token).Start();
        // an open Settings window already shows the failure on the tool's version line
        ToolAutoUpdate.Failed += (name, why) =>
        {
            if (!UiSettings.Current.Notifications || Current.Windows.OfType<EDM.App.Windows.SettingsWindow>().Any(w => w.IsVisible)) return;
            _tray?.ShowBalloonTip(4000, $"Could not download {name}", why, WinForms.ToolTipIcon.Error);
        };
        _clock.Tick += (_, _) => ClockTick();
        _clock.Start();
        if (!args.Contains("--background")) ShowMain();
        else // created but hidden, shown from the tray; once start-up settles, give back what it used
            _ = Task.Delay(5000).ContinueWith(_ => Dispatcher.BeginInvoke(() => { if (_main?.IsVisible != true) MemoryTrim.Now(); }));
        var problems = _session.Problems.ToList();
        if (SettingsFile.Problem is { } settingsProblem) problems.Add(new("Settings could not be read", settingsProblem));
        _ = BatchHistory.All; // read now, so a damaged batches.json is reported with the rest
        if (BatchHistory.Problem is { } batchProblem) problems.Add(new("The batch list could not be read", batchProblem));
        foreach (var p in problems)
            _ = Dispatcher.BeginInvoke(() => DialogWindow.Info(_main is { IsVisible: true } ? _main : null, p.Title, p.Message));
        if (firstRun) _ = Dispatcher.BeginInvoke(SayToolsDownloading);
        var uic = Array.IndexOf(args, "--ui-commands");
        if (uic >= 0 && uic + 1 < args.Length) UiCommands.Start(args[uic + 1]);
    }

    /// <summary>
    /// First launch: says that the helper tools still missing are being downloaded in the background (by <see cref="ToolAutoUpdate"/>),
    /// in a dialog over the main window, or in a tray balloon when EDM started hidden.
    /// </summary>
    void SayToolsDownloading()
    {
        var draft = SettingsDraft.Of(_mgr!.Config);
        var missing = new[] { draft.Ffmpeg, draft.YtDlp, draft.Deno }.Where(t => t.Source == ToolSource.Own && t.Effective == null).Select(t => t.Name).ToList();
        if (missing.Count == 0) return;
        var names = missing.Count == 1 ? missing[0] : string.Join(", ", missing[..^1]) + " and " + missing[^1];
        var (tools, ready, their) = missing.Count == 1 ? ("helper tool", "the tool is ready", "its") : ("helper tools", "the tools are ready", "their");
        if (_main is { IsVisible: true })
            DialogWindow.Info(_main, "Welcome to Easy Download Manager!",
                $"EDM is downloading the {tools} it needs for video downloads ({names}). Video downloads from YouTube and other sites will work once {ready}. Regular file downloads work now.\n\n"
                + $"You can check {their} progress in Settings → Tools.");
        else
            _tray?.ShowBalloonTip(6000, "Welcome to Easy Download Manager!", $"EDM is downloading the {tools} it needs for video downloads ({names}).", WinForms.ToolTipIcon.Info);
    }

    /// <summary>A download held by <see cref="DownloadManager.ConfirmStarts"/>: start it, keep it paused in the list, or drop it.</summary>
    void ConfirmStart(DownloadJob j)
    {
        if (_mgr == null || j.State != JobState.Paused) return;
        var dlg = new ConfirmStartWindow(j, _mgr.Config);
        OwnByMain(dlg);
        dlg.ShowDialog();
        switch (dlg.Choice)
        {
            case ConfirmStartWindow.Answer.Start:
                if (_mgr.ResumeUnattended(j) && UiSettings.Current.ShowProgressWindow) ShowProgress(j);
                break;
            case ConfirmStartWindow.Answer.Cancel:
                _ = _mgr.RemoveAsync(j.Id, false).ContinueWith(t =>
                    Dispatcher.BeginInvoke(() => DialogWindow.Info(null, "Could not cancel the download", t.Exception!.GetBaseException().Message)),
                    TaskContinuationOptions.OnlyOnFaulted);
                break;
        }
    }

    /// <summary>Centers a dialog on the main window when that is showing; otherwise the dialog stands alone.</summary>
    void OwnByMain(Window dlg)
    {
        if (_main is { IsVisible: true }) { dlg.Owner = _main; dlg.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
    }

    /// <summary>The tray menu as it is right now: the pause / resume entries name the picked batch and are enabled only when they would do something.</summary>
    List<TrayMenu.Item> TrayMenuItems()
    {
        // with a batch picked in the main window, pause / resume act on that batch only
        List<DownloadJob> Scope() => (_main?.ListModel ?? new DownloadList()).BatchScope(_mgr!.Jobs);
        var suffix = _main?.ListModel.BatchSuffix(BatchHistory.All) ?? "";
        var scope = Scope();
        var items = new List<TrayMenu.Item>
        {
            new("Show Easy Download Manager", ShowMain),
            new("Add URL...", () => _main!.ShowAdd(null)),
            new(""),
            new("Pause all" + suffix, () => _mgr!.PauseAll(Scope()), scope.Any(j => j.State.CanPause())),
            new("Resume all" + suffix, () => _mgr!.ResumeAll(Scope()), scope.Any(DownloadManager.ResumesUnattended)), // the same rule the click applies
            new("Open downloads folder", () => ShellOpen.OpenFolder(_mgr!.Config.DownloadDir, create: true)),
            new("Settings...", () => _main!.ShowSettings()),
        };
        if (_shutdownIssued) items.Add(new("Cancel shutdown", CancelShutdown));
        items.Add(new(""));
        items.Add(new("Exit", ExitApp));
        return items;
    }

    void BuildTray()
    {
        _trayIcon = AppIcon.ToTrayIcon();
        _tray = new WinForms.NotifyIcon { Icon = _trayIcon, Text = "Easy Download Manager", Visible = true };
        _tray.MouseUp += (_, ev) => { if (ev.Button == WinForms.MouseButtons.Right) TrayMenu.Show(TrayMenuItems(), ThemeService.Dark); };
        _tray.MouseClick += (_, ev) => { if (ev.Button == WinForms.MouseButtons.Left) ShowMain(); };
        _tray.DoubleClick += (_, _) => ShowMain();
        _tray.BalloonTipClicked += (_, _) => ShowMain();
    }

    // ------------------------------------------------------------ notifications: JobWatcher decides, these only present
    readonly JobWatcher _watcher;

    void WireWatcher()
    {
        _watcher.LoginNeeded += e => Dispatcher.BeginInvoke(() =>
        {
            // a protected file asks for a login, then retries
            var j = e.Job;
            var dlg = new CredentialsWindow(j.Url);
            OwnByMain(dlg);
            if (dlg.ShowDialog() == true && dlg.Header != null)
            {
                // the login is a fresh link with one header; a job that started or finished meanwhile is left as it is
                var link = new DownloadRequest { Url = j.Url };
                link.Headers["Authorization"] = dlg.Header;
                _mgr?.Relink(j, link, RelinkKind.Refresh);
            }
        });
        _watcher.BatchFinished += e =>
        {
            // the banner is for failures only; a success has the completion window
            bool balloon = UiSettings.Current.Notifications && _tray != null && e.Failed > 0, window = UiSettings.Current.CompletionWindow;
            Dispatcher.BeginInvoke(() =>
            {
                if (balloon) _tray?.ShowBalloonTip(4000, "Batch finished", e.Summary.Replace(": ", "\n"), WinForms.ToolTipIcon.Warning);
                if (window && e.Jobs.Count > 0) new CompletionWindow("Batch finished", e.Summary, e.Jobs, _mgr!).Show();
            });
        };
        _watcher.JobCompleted += e =>
        {
            if (!UiSettings.Current.CompletionWindow) return;
            Dispatcher.BeginInvoke(() =>
            {
                if (e.Job.FilePath != null) new CompletionWindow("Download complete", e.Name, new[] { e.Job }, _mgr!).Show();
            });
        };
        _watcher.JobFailed += e =>
        {
            if (!(UiSettings.Current.Notifications && _tray != null)) return;
            Dispatcher.BeginInvoke(() =>
            {
                // Windows queues balloons and shows each in turn, so repeated Retry clicks would make them pile up. A job whose progress
                // window is open already shows its error there, and one job gets at most one balloon a minute.
                if (_progress.TryGetValue(e.Job.Id, out var pw) && pw.IsLoaded && pw.IsVisible) return;
                var now = DateTime.UtcNow;
                if (_failedBalloon.TryGetValue(e.Job.Id, out var last) && now - last < TimeSpan.FromMinutes(1)) return;
                _failedBalloon[e.Job.Id] = now;
                _tray?.ShowBalloonTip(4000, "Download failed", $"{e.Name}\n{e.Error}", WinForms.ToolTipIcon.Error);
            });
        };
        // both come from the clock tick, which runs on the UI thread
        _watcher.AllDoneCanceled += () =>
        {
            _main?.AfterReset();
            _tray?.ShowBalloonTip(4000, "Nothing completed", "The 'when all done' action was canceled because no download finished.", WinForms.ToolTipIcon.Warning);
        };
        _watcher.AllDone += e => RunAfterDone(e.Action);
    }

    readonly Dictionary<string, ProgressWindow> _progress = new();
    readonly Dictionary<string, DateTime> _failedBalloon = new();

    /// <summary>Per-download window: progress, connection map, pause/resume, speed cap, connection count.</summary>
    public void ShowProgress(DownloadJob j)
    {
        if (_mgr == null || _exiting) return;
        if (_progress.TryGetValue(j.Id, out var w) && w.IsLoaded)
        {
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
            return;
        }
        w = new ProgressWindow(_mgr, j);
        _progress[j.Id] = w;
        w.Closed += (_, _) => _progress.Remove(j.Id);
        w.Show();
        w.Activate();
    }

    // ------------------------------------------------------------ "when all done"
    readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    bool _shutdownIssued;

    void CancelShutdown() { if (!_shutdownIssued) return; _shutdownIssued = false; PowerActions.CancelPending(); }

    public AfterDoneAction AfterDone
    {
        get => _watcher.Pending;
        set
        {
            // only cancel a shutdown EDM itself scheduled; never someone else's pending one
            if (_shutdownIssued && value != AfterDoneAction.Shutdown) CancelShutdown();
            _watcher.Arm(value);
        }
    }

    void ClockTick()
    {
        if (_mgr == null || _exiting) return;
        _watcher.Tick();
    }

    /// <summary>The watcher decided every download is done: run the action the user picked.</summary>
    void RunAfterDone(AfterDoneAction act)
    {
        _main?.AfterReset();
        if (act == AfterDoneAction.Exit) { ExitApp(); return; }
        _tray?.ShowBalloonTip(4000, "Downloads finished", act == AfterDoneAction.Shutdown ? "Shutting down in 60 seconds. Use 'Cancel shutdown' in the tray menu to cancel." : act.Label() + " now.", WinForms.ToolTipIcon.Info);
        _mgr?.Save();
        PowerActions.RunSystem(act);
        if (act == AfterDoneAction.Shutdown) _shutdownIssued = true;
    }

    void ShowMain()
    {
        if (_main == null) return;
        if (!_main.IsVisible) { ThemeService.CheckSystem(); _main.Show(); }
        if (_main.WindowState == WindowState.Minimized) _main.WindowState = WindowState.Normal;
        _main.Activate();
        _main.Topmost = true; _main.Topmost = false;
    }

    bool _exiting;
    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        _clock.Stop();
        try { _cts.Cancel(); _showEvent?.Set(); } catch { }
        if (_main != null) { _main.ReallyClose = true; _main.Close(); }
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); }
        _trayIcon?.Dispose();
        if (_session != null) { _session.Manager.PauseAll(); _session.Dispose(); }
        UiSettings.Current.SaveOrReport(null);
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _appMutex?.ReleaseMutex(); } catch { }
        base.OnExit(e);
    }
}
