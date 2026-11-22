using System.Diagnostics;
using System.Text;

namespace EDM.Extraction;

/// <summary>What one yt-dlp run left behind. <see cref="JsRuntimeGiven"/>: a JavaScript runtime (deno) was passed to it.</summary>
public sealed record YtDlpRun(int ExitCode, string Output, string Error, bool JsRuntimeGiven);

/// <summary>The yt-dlp program. <see cref="YtDlpProcess"/> runs the real one; tests answer with canned output.</summary>
public interface IYtDlp
{
    /// <summary>
    /// Runs <c>yt-dlp -J --no-playlist [--cookies file] -- url</c> and returns its exit code, stdout (the page's JSON) and stderr.
    /// Canceling <paramref name="ct"/> kills the process and throws <see cref="OperationCanceledException"/>.
    /// Throws <see cref="FileNotFoundException"/> when yt-dlp is not installed.
    /// </summary>
    Task<YtDlpRun> RunAsync(string pageUrl, string? cookiesFile, CancellationToken ct);

    /// <summary>The output of <c>yt-dlp --version</c> (a date like 2025.06.30), or null when it cannot be read. Canceling kills the process.</summary>
    Task<string?> VersionAsync(CancellationToken ct);
}

/// <summary>Runs yt-dlp (<see cref="AppConfig.YtDlpPath"/>, next to the exe, or on PATH) as a hidden process.</summary>
public sealed class YtDlpProcess : IYtDlp
{
    readonly AppConfig _cfg;

    public YtDlpProcess(AppConfig cfg) => _cfg = cfg;

    static string? FindYtDlp(AppConfig cfg) => Tools.Find(cfg.YtDlpPath, "yt-dlp.exe");
    static string? FindDeno(AppConfig cfg) => Tools.Find(cfg.DenoPath, "deno.exe");

    public async Task<YtDlpRun> RunAsync(string pageUrl, string? cookiesFile, CancellationToken ct)
    {
        var yt = FindYtDlp(_cfg) ?? throw new FileNotFoundException(
            "yt-dlp not found. Set its path in Settings, or run: edm config ytdlp <path-to-yt-dlp.exe>");
        var psi = Start(yt);
        foreach (var a in new[] { "-J", "--no-playlist" }) psi.ArgumentList.Add(a);
        // yt-dlp uses a JavaScript runtime to solve YouTube's player challenges; yt-dlp finds deno on PATH by itself, a configured or EDM-installed one is passed explicitly.
        var deno = FindDeno(_cfg);
        if (deno != null) { psi.ArgumentList.Add("--js-runtimes"); psi.ArgumentList.Add("deno:" + deno); }
        if (cookiesFile != null) { psi.ArgumentList.Add("--cookies"); psi.ArgumentList.Add(cookiesFile); }
        psi.ArgumentList.Add("--");
        psi.ArgumentList.Add(pageUrl);
        var (code, output, error) = await RunAsync(psi, ct).ConfigureAwait(false);
        return new YtDlpRun(code, output, error.Trim(), deno != null);
    }

    public async Task<string?> VersionAsync(CancellationToken ct)
    {
        var yt = FindYtDlp(_cfg);
        if (yt == null) return null;
        // remembered per file, so each failed extraction does not run yt-dlp again just to read its version
        return await ToolInstaller.CachedVersionAsync(yt, async exe =>
        {
            var psi = Start(exe);
            psi.ArgumentList.Add("--version");
            try { var v = (await RunAsync(psi, ct).ConfigureAwait(false)).Output.Trim(); return v.Length == 0 ? null : v; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return null; }
        }).ConfigureAwait(false);
    }

    // The working folder is the temp folder: yt-dlp writes temporary files into it, and the engine started by the browser inherits
    // C:\Windows\System32, where that fails with "Permission denied".
    static ProcessStartInfo Start(string exe) => new(exe)
    {
        WorkingDirectory = Path.GetTempPath(), UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
    };

    static async Task<(int Code, string Output, string Error)> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
        using var p = Process.Start(psi) ?? throw new InvalidOperationException("cannot start yt-dlp");
        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        var errTask = p.StandardError.ReadToEndAsync(ct);
        var output = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return (p.ExitCode, output, await errTask.ConfigureAwait(false));
    }
}
