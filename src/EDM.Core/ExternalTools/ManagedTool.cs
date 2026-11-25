namespace EDM.ExternalTools;

/// <summary>Where a helper tool (ffmpeg, yt-dlp, deno) comes from: the PATH, a copy the user located, or EDM's own copy in its tools folder (the default).</summary>
public enum ToolSource { Path, Local, Own }

/// <summary>What a version check found. <see cref="Have"/> is null when the version could not be read; <see cref="Newest"/> is null when the latest release could not be looked up.</summary>
public sealed record ToolVersion(string? Have, string? Newest)
{
    public bool Behind => Have != null && Newest != null && Compare(Have, Newest) < 0;

    /// <summary>Orders two version strings: numerically when both are dotted numbers (2.10.0 is newer than 2.9.0), else as text.</summary>
    public static int Compare(string a, string b) =>
        Version.TryParse(a, out var va) && Version.TryParse(b, out var vb) ? va.CompareTo(vb) : string.CompareOrdinal(a, b);
    public bool UpToDate => Have != null && Newest != null && !Behind;
}

/// <summary>What "Download / Update" did. <see cref="AlreadyNewest"/> means nothing was installed.</summary>
public sealed record ToolInstall(bool AlreadyNewest, string? Have, string Path, bool SwitchedToOwn);

/// <summary>
/// One helper tool and the rules for which file EDM runs: the chosen <see cref="ToolSource"/>, the saved-path form of that choice,
/// the file that choice resolves to, the status when it resolves to nothing, version versus the newest release, and where an
/// install or update goes. The Settings window only renders this and forwards clicks.
/// </summary>
public sealed class ManagedTool
{
    public string Name { get; }
    public string Exe { get; }
    /// <summary>EDM's own copy in the tools folder (may not exist yet).</summary>
    public string OwnPath { get; }

    readonly Func<string, Task<string?>> _current;
    readonly Func<CancellationToken, Task<string>> _latest;
    readonly Func<IProgress<double>, CancellationToken, string?, Task<string>> _install;
    readonly Func<string, string?> _findOnPath;

    public ToolSource Source { get; set; } = ToolSource.Own;
    public string LocalPath { get; set; } = "";

    /// <param name="current">Reads a file's version.</param>
    /// <param name="latest">Looks up the newest release.</param>
    /// <param name="install">Installs the newest release at the given target path (null = EDM's own copy) and returns the path.</param>
    /// <param name="findOnPath">Seam for PATH lookup (default <see cref="Tools.FindOnPath"/>).</param>
    public ManagedTool(string name, string exe, string ownPath,
        Func<string, Task<string?>> current,
        Func<CancellationToken, Task<string>> latest, Func<IProgress<double>, CancellationToken, string?, Task<string>> install,
        Func<string, string?>? findOnPath = null)
    {
        Name = name; Exe = exe; OwnPath = ownPath;
        _current = current; _latest = latest; _install = install;
        _findOnPath = findOnPath ?? Tools.FindOnPath;
    }

    public static ManagedTool Ffmpeg() => new("ffmpeg", "ffmpeg.exe", ToolInstaller.FfmpegExe,
        ToolInstaller.FfmpegVersionAsync, ToolInstaller.LatestFfmpegAsync,
        (pr, ct, target) => ToolInstaller.InstallFfmpegAsync(pr, ct, target));

    public static ManagedTool YtDlp() => new("yt-dlp", "yt-dlp.exe", ToolInstaller.YtDlpExe,
        e => ToolInstaller.VersionOfAsync(e), ToolInstaller.LatestYtDlpAsync,
        (pr, ct, target) => ToolInstaller.InstallYtDlpAsync(pr, ct, target));

    public static ManagedTool Deno() => new("deno", "deno.exe", ToolInstaller.DenoExe,
        ToolInstaller.DenoVersionAsync, ToolInstaller.LatestDenoAsync,
        (pr, ct, target) => ToolInstaller.InstallDenoAsync(pr, ct, target));

    // ---- source choice and the saved form of it
    /// <summary>The tool's copy on PATH, or null.</summary>
    public string? OnPath => _findOnPath(Exe);

    /// <summary>Picks the source a saved path stands for. Empty means PATH; EDM's tools-folder file means EDM's copy; anything else is a local copy.</summary>
    public void Choose(string configured)
    {
        var p = configured.Trim();
        if (p.Length == 0) Source = ToolSource.Path;
        else if (string.Equals(p, OwnPath, StringComparison.OrdinalIgnoreCase)) Source = ToolSource.Own;
        else { Source = ToolSource.Local; LocalPath = p; }
    }

    /// <summary>The path to save in the settings: empty means PATH.</summary>
    public string Configured => Source == ToolSource.Own ? OwnPath : Source == ToolSource.Local ? LocalPath.Trim() : "";

    /// <summary>The path to show for the current source.</summary>
    public string DisplayPath => Source == ToolSource.Path ? OnPath ?? "" : Source == ToolSource.Own ? (File.Exists(OwnPath) ? OwnPath : "") : Source == ToolSource.Local ? LocalPath : "";

    /// <summary>The PATH source is only valid while the tool is on PATH: the Settings window chooses EDM's copy when it is not.</summary>
    public void FixSource() { if (Source == ToolSource.Path && OnPath == null) Source = ToolSource.Own; }

    /// <summary>The copy EDM would run for the chosen source, or null when that source has no file.</summary>
    public string? Effective =>
        Source == ToolSource.Path ? OnPath
        : Source == ToolSource.Own ? (File.Exists(OwnPath) ? OwnPath : null)
        : File.Exists(LocalPath.Trim()) ? LocalPath.Trim() : null;

    /// <summary>
    /// Status for the version line when the chosen source has no file. A local copy with no file is not saved (Save keeps the
    /// setting from before), and says so.
    /// </summary>
    public string MissingStatus =>
        Source == ToolSource.Path ? "Not on PATH" : Source == ToolSource.Own ? "Not downloaded yet"
        : (LocalPath.Trim().Length == 0 ? "No file selected" : "That file does not exist") + ": Save keeps the setting from before";

    // ---- versions
    // shared by every window: the newest version per tool (30 min)
    static readonly Dictionary<string, (DateTime At, string Latest)> Cache = new();
    Task<string>? _latestTask;

    /// <summary>The newest release: from a lookup made within the last 30 minutes, else one lookup per instance (a failed or canceled one is retried).</summary>
    public Task<string> LatestAsync(CancellationToken ct)
    {
        lock (Cache) if (Cache.TryGetValue(Name, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromMinutes(30)) return Task.FromResult(hit.Latest);
        var task = _latestTask is { IsFaulted: false, IsCanceled: false } t ? t : _latestTask = _latest(ct);
        return Remember(task);
    }

    async Task<string> Remember(Task<string> task)
    {
        var v = await task.ConfigureAwait(false);
        lock (Cache) Cache[Name] = (DateTime.UtcNow, v);
        return v;
    }

    /// <summary>Forgets what was looked up (for tests; the cache is process-wide).</summary>
    public static void ForgetLatest() { lock (Cache) Cache.Clear(); }

    /// <summary>Current version of the effective copy against the newest release. A failed or timed-out read or lookup leaves that part null; canceling <paramref name="ct"/> throws.</summary>
    public async Task<ToolVersion> CheckAsync(CancellationToken ct)
    {
        var path = Effective;
        var latest = LatestAsync(ct);
        string? have = null, newest = null;
        try { if (path != null) have = await ToolInstaller.CachedVersionAsync(path, _current).ConfigureAwait(false); } catch { }
        try { newest = await latest.ConfigureAwait(false); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; } catch { }
        return new ToolVersion(have, newest);
    }

    // ---- download / update
    /// <summary>Where an install goes: a PATH or local copy is updated in place; EDM's own copy, or a local choice with no file yet, goes to EDM's tools folder.</summary>
    string InstallTarget => Effective is { } e && Source != ToolSource.Own ? e : OwnPath;

    // one install per tool at a time: the Settings window and the background updater write the same files
    static readonly Dictionary<string, SemaphoreSlim> Installing = new();
    static SemaphoreSlim InstallLock(string name) { lock (Installing) return Installing.TryGetValue(name, out var s) ? s : Installing[name] = new SemaphoreSlim(1, 1); }

    /// <summary>
    /// Download or update. With a file in place the newest version is checked first and nothing is installed when it is already there.
    /// When the install lands in EDM's tools folder while another source was chosen, the source switches to EDM's copy.
    /// <paramref name="status"/> reports what is happening ("Checking...", "Downloading...").
    /// </summary>
    public async Task<ToolInstall> GetAsync(IProgress<double> progress, Action<string> status, CancellationToken ct)
    {
        var gate = InstallLock(Name);
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try { return await GetLockedAsync(progress, status, ct).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    async Task<ToolInstall> GetLockedAsync(IProgress<double> progress, Action<string> status, CancellationToken ct)
    {
        var effective = Effective;
        if (effective != null)
        {
            status($"Checking for a newer {Name}…");
            var latest = await LatestAsync(ct).ConfigureAwait(false);
            var have = await ToolInstaller.CachedVersionAsync(effective, _current).ConfigureAwait(false);
            if (have != null && ToolVersion.Compare(have, latest) >= 0) return new ToolInstall(true, have, effective, false);
        }
        var target = InstallTarget;
        status($"Downloading {Name}…");
        var path = await _install(progress, ct, target).ConfigureAwait(false);
        var switched = Source == ToolSource.Local && target == OwnPath;
        if (switched) Source = ToolSource.Own;
        return new ToolInstall(false, await _current(path).ConfigureAwait(false), path, switched);
    }
}
