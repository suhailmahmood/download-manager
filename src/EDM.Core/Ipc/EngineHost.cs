using System.Text.Json.Nodes;

namespace EDM.Ipc;

/// <summary>
/// Who runs the engine. The engine is owned by whichever process holds the daemon mutex and serves the pipe: the headless
/// "edm serve" or the GUI app. This module holds the names that identify an instance (pipe, mutexes, show event), the
/// rule for claiming ownership, and the handover from a headless engine to the GUI (ask it to leave, wait for it to
/// release the mutex, learn which of its jobs to resume). Hosts only decide how to show themselves and when to exit.
/// </summary>
public sealed class EngineHost : IDisposable
{
    /// <summary>The host of this process's instance (see <see cref="Instance"/>).</summary>
    public static EngineHost Current => _current ??= new(Instance.Suffix, AppConfig.Dir);
    static EngineHost? _current;

    public string PipeName { get; }
    public string DaemonMutexName { get; }
    /// <summary>Held by the GUI app for its whole life (one window set per instance).</summary>
    public string AppMutexName { get; }
    /// <summary>Set by a second GUI start to bring the first one's window to the front.</summary>
    public string ShowEventName { get; }
    readonly string _dataDir;
    /// <summary>The thread that holds the daemon mutex while this process owns the engine (a mutex belongs to the thread that took it), and the signal that lets it go.</summary>
    Thread? _holder;
    ManualResetEventSlim? _letGo;

    /// <param name="suffix">Instance suffix ("" or "-name"); a distinct suffix gives a fully separate engine, which is how tests run beside the real one.</param>
    /// <param name="dataDir">Where jobs.json lives.</param>
    public EngineHost(string suffix, string dataDir)
    {
        PipeName = "EDM-ipc" + suffix;
        DaemonMutexName = @"Local\EDM-daemon" + suffix;
        AppMutexName = @"Local\EDM-app" + suffix;
        ShowEventName = @"Local\EDM-app-show" + suffix;
        _dataDir = dataDir;
    }

    public string DataDir => _dataDir;

    /// <summary>True once this process holds the daemon mutex, so it may serve the pipe and run jobs.</summary>
    public bool OwnsEngine => _holder != null;

    /// <summary>Ids of the jobs the previous engine was running at takeover; resume these once the new manager has loaded them.</summary>
    public IReadOnlySet<string> ResumeIds { get; private set; } = new HashSet<string>();

    /// <summary>True if some process serves the pipe right now.</summary>
    internal bool IsEngineRunning() => IpcClient.IsListening(PipeName);

    /// <summary>Claims ownership without waiting. False when another process already owns the engine. Any thread may call this and <see cref="Release"/>.</summary>
    public bool TryOwn()
    {
        if (_holder != null) return true;
        bool got = false;
        using var ready = new ManualResetEventSlim();
        var letGo = new ManualResetEventSlim();
        var holder = new Thread(() =>
        {
            // created or not, the mutex is ours only if nobody holds it: it can exist unowned while another process keeps a handle open
            using var m = new Mutex(false, DaemonMutexName);
            try { got = m.WaitOne(0); }
            catch (AbandonedMutexException) { got = true; } // the last owner died holding it: the mutex is ours now
            ready.Set();
            if (!got) return;
            letGo.Wait();
            m.ReleaseMutex();
        }) { IsBackground = true, Name = "EDM engine ownership" };
        holder.Start();
        ready.Wait();
        if (!got) { holder.Join(); letGo.Dispose(); return false; }
        _holder = holder; _letGo = letGo;
        Log.Write("engine", $"this process now owns the engine (pipe {PipeName}, data in {_dataDir})");
        return true;
    }

    /// <summary>
    /// Claims ownership, first asking a running engine to shut down. Waits up to <paramref name="timeout"/> for it to let go
    /// (it saves its jobs first, which can take ~10 s) without blocking the calling thread. Returns <see cref="OwnsEngine"/>:
    /// false means a previous engine is still there and its jobs must not be resumed here.
    /// </summary>
    public async Task<bool> TakeOverAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        bool asked = false;
        // a busy engine can miss one connection attempt, so the request to leave is retried until it gets through
        while (!TryOwn())
        {
            if (!asked) asked = await AskToLeaveAsync().ConfigureAwait(false);
            if (DateTime.UtcNow >= until) { Log.Write("engine", "the running engine did not let go in time, taking over failed"); ResumeIds = new HashSet<string>(); return false; }
            await Task.Delay(100).ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Remembers which of the running engine's jobs to resume and asks it to shut down (it saves its jobs first). False when the request did not get through.</summary>
    async Task<bool> AskToLeaveAsync()
    {
        try
        {
            await using var p = await IpcClient.ConnectAsync(500, PipeName).ConfigureAwait(false);
            if (p == null) return false;
            Log.Write("engine", "another engine runs, asking it to shut down");
            ResumeIds = DownloadManager.ActiveJobIds(_dataDir);
            // the engine may stop before it answers: once connected, the request counts as made
            try { await IpcClient.RequestAsync(p, Protocol.Request("shutdown").ToJsonString()).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false); } catch { }
            return true;
        }
        catch { return false; }
    }

    public void Release()
    {
        if (_holder == null) return;
        Log.Write("engine", "this process lets go of the engine");
        _letGo!.Set();
        _holder.Join();
        _letGo.Dispose();
        _holder = null; _letGo = null;
    }

    public void Dispose() => Release();
}
