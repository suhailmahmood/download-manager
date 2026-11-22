using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;

namespace EDM.Ipc;

/// <summary>
/// Native messaging relay: length-prefixed JSON on stdio to the engine's pipe, filtered by the browser policy in <see cref="Protocol"/>.
/// The extension keeps one relay open for many messages and may send the next before the last is answered (a quality list
/// can take seconds to extract), so each message is relayed on its own as soon as it arrives. Replies can therefore come back
/// out of order: the message's "reqId" is echoed in its reply so the extension can match them.
/// </summary>
public static class NativeHost
{
    /// <summary>Largest message the browser takes from a native host (Chrome and Firefox: 1 MB).</summary>
    const int MaxReplyBytes = 1024 * 1024;
    /// <summary>Largest message accepted from the browser; a bigger length prefix ends the relay.</summary>
    const int MaxRequestBytes = 4 * 1024 * 1024;

    public static async Task<int> RunAsync()
    {
        using var stdin = Console.OpenStandardInput();
        using var stdout = Console.OpenStandardOutput();
        Log.Write("relay", $"started for the browser, working folder {Environment.CurrentDirectory}");
        var output = new SemaphoreSlim(1, 1);
        await using var pool = new EnginePool();
        var lenBuf = new byte[4];
        while (true)
        {
            if (!await ReadExactAsync(stdin, lenBuf)) { Log.Write("relay", "browser closed the port, relay ends"); return 0; }
            int len = BitConverter.ToInt32(lenBuf);
            if (len <= 0 || len > MaxRequestBytes) { Log.Write("relay", $"unusable message length {len}, relay ends"); return 1; }
            var body = new byte[len];
            if (!await ReadExactAsync(stdin, body)) { Log.Write("relay", "browser closed the port mid-message, relay ends"); return 0; }
            _ = RelayAsync(body, pool, stdout, output);
        }
    }

    static async Task RelayAsync(byte[] body, EnginePool pool, Stream stdout, SemaphoreSlim output)
    {
        JsonNode? reqId = null;
        string reply, what = "?";
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var msg = JsonNode.Parse(body)!.AsObject();
            reqId = msg["reqId"]?.DeepClone();
            msg.Remove("reqId");
            what = ((string?)msg["cmd"] ?? "?") + (msg["url"] is JsonValue u ? " " + Log.Url((string?)u) : "");
            if (!Protocol.Sanitize(msg, out var refusal)) { Log.Write("relay", $"refused {what}: {refusal}"); reply = Protocol.Fail(refusal).ToJsonString(); }
            else if ((string?)msg["cmd"] == "log") reply = WriteExtensionLog(msg); // the extension's own events: written here, the engine is not woken for them
            else
            {
                Log.Write("relay", $"#{reqId} {what}: passing to the engine");
                reply = await pool.RequestAsync(msg.ToJsonString()); // single line
                Log.Write("relay", $"#{reqId} {what}: engine answered in {clock.ElapsedMilliseconds} ms");
            }
        }
        catch (Exception e) { Log.Write("relay", $"#{reqId} {what}: failed after {clock.ElapsedMilliseconds} ms: {Log.Err(e)}"); reply = Protocol.Fail(e.Message).ToJsonString(); }
        if (reqId != null)
        {
            JsonObject r;
            try { r = JsonNode.Parse(reply)!.AsObject(); }
            catch { r = Protocol.Fail("unreadable engine reply"); }
            r["reqId"] = reqId;
            reply = r.ToJsonString();
        }
        var rb = Encoding.UTF8.GetBytes(reply);
        if (rb.Length > MaxReplyBytes)
        {
            // the browser closes the port on a bigger message, failing every other call in flight with it
            var r = Protocol.Fail("EDM's reply is too large for the browser");
            if (reqId != null) r["reqId"] = reqId.DeepClone();
            rb = Encoding.UTF8.GetBytes(r.ToJsonString());
        }
        await output.WaitAsync();
        try
        {
            await stdout.WriteAsync(BitConverter.GetBytes(rb.Length));
            await stdout.WriteAsync(rb);
            await stdout.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { } // the browser closed the port
        finally { output.Release(); }
    }

    /// <summary>Writes the lines of a "log" message ({lines: [{t, area, msg}]}) to the log as the extension's.</summary>
    static string WriteExtensionLog(JsonObject msg)
    {
        if (msg["lines"] is JsonArray lines)
            foreach (var l in lines.OfType<JsonObject>().Take(200))
                Log.FromExtension((long?)l["t"] ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), ((string?)l["area"] ?? "?")[..Math.Min(8, ((string?)l["area"] ?? "?").Length)], (string?)l["msg"] ?? "");
        return Protocol.Ok().ToJsonString();
    }

    /// <summary>Idle pipes to the engine, one per request in flight at the busiest moment so far. A pipe left idle can be dead
    /// (the engine restarted, or a GUI took over from the headless one): writing to it fails before the request is delivered,
    /// so the next pipe is tried, and at last a fresh one, which starts the engine when needed.</summary>
    sealed class EnginePool : IAsyncDisposable
    {
        readonly ConcurrentBag<IpcConnection> _idle = new();

        public async Task<string> RequestAsync(string json)
        {
            IpcConnection c;
            while (true)
            {
                if (!_idle.TryTake(out var idle))
                {
                    c = new IpcConnection(await IpcClient.EnsureDaemonAsync(preferApp: true));
                    try { await c.SendAsync(json); } catch { await c.DisposeAsync(); throw; }
                    break;
                }
                try { await idle.SendAsync(json); c = idle; break; }
                catch (IOException) { await idle.DisposeAsync(); }
            }
            try
            {
                var reply = await c.ReceiveAsync();
                _idle.Add(c);
                return reply;
            }
            catch { await c.DisposeAsync(); throw; }
        }

        public async ValueTask DisposeAsync()
        {
            while (_idle.TryTake(out var c)) await c.DisposeAsync();
        }
    }

    static async Task<bool> ReadExactAsync(Stream s, byte[] buf)
    {
        int off = 0;
        while (off < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(off));
            if (n == 0) return false;
            off += n;
        }
        return true;
    }
}
