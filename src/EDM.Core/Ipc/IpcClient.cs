using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;

namespace EDM.Ipc;

/// <summary>Talks to the engine's pipe, starting the engine first when nothing is listening.</summary>
public static class IpcClient
{
    /// <summary>Program + arguments that start the background engine when nothing is listening (the CLI's "serve").</summary>
    static (string exe, string args) DaemonCommand => (Environment.ProcessPath!, "serve");

    /// <summary>One engine start at a time in this process: requests that find no engine together (the relay's several in flight) start it once.</summary>
    static readonly SemaphoreSlim Starting = new(1, 1);

    /// <summary>True if something serves the pipe (the current instance's unless a name is given).</summary>
    public static bool IsListening(string? pipeName = null)
    {
        try { using var p = new NamedPipeClientStream(".", pipeName ?? EngineHost.Current.PipeName, PipeDirection.InOut, PipeOptions.CurrentUserOnly); p.Connect(100); return true; }
        catch { return false; }
    }

    public static async Task<NamedPipeClientStream?> ConnectAsync(int timeoutMs, string? pipeName = null)
    {
        var p = new NamedPipeClientStream(".", pipeName ?? EngineHost.Current.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly); // also checks the server runs as this user
        try { await p.ConnectAsync(timeoutMs).ConfigureAwait(false); return p; }
        catch (Exception e) when (e is TimeoutException or IOException) { await p.DisposeAsync(); return null; }
    }

    /// <summary>The GUI app (published beside edm.exe), started to the tray, or null when it is not there.</summary>
    static (string exe, string args)? AppCommand()
    {
        var dir = Path.GetDirectoryName(Environment.ProcessPath);
        var exe = dir == null ? null : Path.Combine(dir, "EasyDownloadManager.exe");
        return exe != null && File.Exists(exe) ? (Path.GetFullPath(exe), "--background") : null;
    }

    /// <summary>Connects to the engine, starting it first when nothing listens. With preferApp the GUI app is started to the tray (so its windows work), else the headless "serve".</summary>
    public static async Task<NamedPipeClientStream> EnsureDaemonAsync(bool preferApp = false)
    {
        if (await ConnectAsync(200) is { } p) return p;
        await Starting.WaitAsync().ConfigureAwait(false);
        try
        {
            // another request of this process may have started the engine while this one waited
            if (await ConnectAsync(200) is { } ready) return ready;
            var app = preferApp ? AppCommand() : null;
            var (exe, args) = app ?? DaemonCommand;
            Log.Write("engine", $"nothing listens on the pipe, starting {(app != null ? "the app" : "the headless engine")}: {exe} {args}");
            var woke = System.Diagnostics.Stopwatch.StartNew();
            // UseShellExecute=true: the daemon must not inherit our stdin/stdout (Chrome's native-messaging pipes).
            // Hidden only for the console daemon: a hidden start style would also hide the first window the GUI app opens (the progress window).
            try
            {
                Process.Start(new ProcessStartInfo(exe, args)
                {
                    UseShellExecute = true, WindowStyle = app != null ? ProcessWindowStyle.Normal : ProcessWindowStyle.Hidden,
                });
            }
            catch (Exception e) { Log.Write("engine", $"could not start {exe}: {Log.Err(e)}"); throw; }
            // the first start after boot loads the app cold; give up under the extension's 30 s deadline, so it shows this error rather than its own
            var until = Environment.TickCount64 + 25_000;
            while (Environment.TickCount64 < until)
            {
                if (await ConnectAsync(200) is { } q) { Log.Write("engine", $"engine answers after {woke.ElapsedMilliseconds} ms"); return q; }
                await Task.Delay(100).ConfigureAwait(false);
            }
            Log.Write("engine", "engine did not answer within 25 s");
            throw new IOException("EDM engine did not start");
        }
        finally { Starting.Release(); }
    }

    /// <summary>One request on a pipe that carries nothing else. A pipe that carries several requests needs an <see cref="IpcConnection"/>,
    /// because a reader made per request can buffer the start of the next reply and lose it.</summary>
    public static async Task<string> RequestAsync(NamedPipeClientStream pipe, string json)
    {
        await using var c = new IpcConnection(pipe, ownsPipe: false);
        return await c.RequestAsync(json);
    }

    /// <summary>One request on a fresh connection (starting the engine if needed); an {ok:false} reply throws with its error.</summary>
    public static async Task<JsonObject> CallAsync(JsonObject request)
    {
        await using var pipe = await EnsureDaemonAsync();
        var reply = JsonNode.Parse(await RequestAsync(pipe, request.ToJsonString()))!.AsObject();
        if (!(bool)reply["ok"]!) throw new InvalidOperationException((string?)reply["error"] ?? "request failed");
        return reply;
    }
}

/// <summary>A pipe to the engine that carries any number of requests, one at a time, through one reader and one writer.</summary>
public sealed class IpcConnection(NamedPipeClientStream pipe, bool ownsPipe = true) : IAsyncDisposable
{
    static readonly UTF8Encoding Utf8 = new(false);
    readonly StreamWriter _wr = new(pipe, Utf8, leaveOpen: true) { AutoFlush = true };
    readonly StreamReader _rd = new(pipe, Utf8, leaveOpen: true);

    /// <summary>Writes one request line. Throws IOException when the engine has gone, in which case the request never reached it.</summary>
    public Task SendAsync(string json) => _wr.WriteLineAsync(json);

    /// <summary>Reads one reply line.</summary>
    public async Task<string> ReceiveAsync() => await _rd.ReadLineAsync() ?? throw new IOException("engine closed the pipe");

    public async Task<string> RequestAsync(string json) { await SendAsync(json); return await ReceiveAsync(); }

    public async ValueTask DisposeAsync()
    {
        try { await _wr.DisposeAsync(); } catch (IOException) { } // flushing into a broken pipe
        _rd.Dispose();
        if (ownsPipe) await pipe.DisposeAsync();
    }
}
