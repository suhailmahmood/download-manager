namespace EDM.Ipc;

/// <summary>Something that went wrong while the engine started, for the host to show (the GUI in a dialog, <c>edm serve</c> on stderr).</summary>
public sealed record StartupProblem(string Title, string Message);

/// <summary>
/// One process's run of the engine: owning it (or taking it over from a headless engine), the <see cref="DownloadManager"/> over the
/// data folder, the jobs handed over, the pipe, and what went wrong at start. The GUI and <c>edm serve</c> are its two hosts; they only
/// show <see cref="Problems"/> and decide what the pipe's <c>show</c> and <c>shutdown</c> do.
/// A session that does not own the engine (another one is still running) loads the list read-only and serves nothing, so it never
/// overwrites the running engine's jobs.json and never runs a job twice.
/// </summary>
public sealed class EngineSession : IDisposable
{
    readonly EngineHost _host;
    readonly IReadOnlySet<string> _handedOver;
    bool _started;

    EngineSession(EngineHost host, AppConfig config, IReadOnlySet<string> handedOver)
    {
        _host = host;
        _handedOver = handedOver;
        Manager = new DownloadManager(config, host.DataDir, readOnly: !host.OwnsEngine);
        var problems = new List<StartupProblem>();
        if (!host.OwnsEngine)
            problems.Add(new("Another EDM engine is still running",
                "EDM could not take over from the engine that was already running, so this window shows the download list as last saved and does not save it. Exit EDM and start it again."));
        if (Manager.CorruptListFile is { } corrupt)
            problems.Add(new("Download list could not be read", $"The saved download list was damaged, so EDM started with an empty list. The damaged file was kept as:\n{corrupt}"));
        if (Manager.ListLoadError is { } loadError)
            problems.Add(new("Download list could not be read", loadError));
        Problems = problems;
    }

    public DownloadManager Manager { get; }
    public bool OwnsEngine => _host.OwnsEngine;
    public IReadOnlyList<StartupProblem> Problems { get; }

    /// <summary>
    /// The GUI's start: asks a running engine to leave and waits up to <paramref name="timeout"/> for it, without blocking the calling thread.
    /// The jobs it was running are resumed by <see cref="Start"/>. When it does not leave in time, the session does not own the engine.
    /// </summary>
    public static async Task<EngineSession> TakeOverAsync(EngineHost host, AppConfig config, TimeSpan timeout)
    {
        var owns = await host.TakeOverAsync(timeout).ConfigureAwait(false);
        return new EngineSession(host, config, owns ? host.ResumeIds : new HashSet<string>());
    }

    /// <summary><c>edm serve</c>'s start: claims the engine without waiting. Null when another process already owns it.</summary>
    public static EngineSession? TryOpen(EngineHost host, AppConfig config) =>
        host.TryOwn() ? new EngineSession(host, config, new HashSet<string>()) : null;

    /// <summary>
    /// Resumes the jobs handed over by the previous engine and serves the pipe with <paramref name="server"/> until <paramref name="ct"/>.
    /// Call once, after the host has subscribed to the manager's events. Without ownership nothing is resumed or served.
    /// </summary>
    public Task Start(IpcServer server, CancellationToken ct)
    {
        if (_started) throw new InvalidOperationException("The engine session was already started.");
        _started = true;
        if (!OwnsEngine) return Task.CompletedTask;
        Manager.ResumeAll(Manager.Jobs.Where(j => _handedOver.Contains(j.Id) && j.State == JobState.Paused));
        return Task.Run(() => server.RunAsync(ct), CancellationToken.None);
    }

    /// <summary>Stops the running jobs, saves the list (when owned) and lets go of the engine.</summary>
    public void Dispose()
    {
        Manager.Dispose();
        _host.Release();
    }
}
