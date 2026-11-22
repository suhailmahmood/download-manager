using System.Diagnostics;
using System.Text;

namespace EDM.Diagnostics;

/// <summary>
/// The one event log of EDM, <c>edm.log</c> beside settings.json. The engine, the GUI, the browser relay, the CLI and (through the
/// relay's "log" command) the browser extension all append to it, one line per event: time, who wrote it (process and id, or
/// <c>ext</c> for the extension), the area, and the message. It records the path of a download from the click to the finished
/// file, so a failure can be traced afterwards. Never holds a cookie, a header value, a signature or the query of an address
/// (see <see cref="Url"/>). At 1 MB the file becomes edm.log.old, replacing the previous one.
/// Writing never throws and never waits for another process for long: a line that cannot be written is dropped.
/// </summary>
public static class Log
{
    const long MaxBytes = 1_000_000;
    static readonly object Gate = new();
    static readonly string Who = Process.GetCurrentProcess().ProcessName.ToLowerInvariant() + ":" + Environment.ProcessId;
    static string? _file;

    /// <summary>Where the log is written; default edm.log in <see cref="AppConfig.Dir"/>. Tests point it at a folder of their own.</summary>
    public static string File
    {
        get => _file ??= Path.Combine(AppConfig.Dir, "edm.log");
        set => _file = value;
    }

    /// <summary>One event of <paramref name="area"/> (a short word: relay, engine, page, menu, job, http ...).</summary>
    public static void Write(string area, string message) => Append(DateTime.Now, Who, area, message);

    /// <summary>One event reported by the extension, with the time it happened there.</summary>
    public static void FromExtension(long epochMs, string area, string message) =>
        Append(DateTimeOffset.FromUnixTimeMilliseconds(epochMs).LocalDateTime, "ext", area, message);

    static void Append(DateTime at, string who, string area, string message)
    {
        try
        {
            var line = $"{at:yyyy-MM-dd HH:mm:ss.fff}  {who,-18}  {area,-8}  {message.Replace("\r", "").Replace('\n', ' ')}\n";
            lock (Gate)
            {
                var path = File;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // another process may rotate or hold the file at the same moment: one retry, then the line is dropped
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        if (System.IO.File.Exists(path) && new FileInfo(path).Length > MaxBytes) System.IO.File.Move(path, path + ".old", true);
                        using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
                        var bytes = Encoding.UTF8.GetBytes(line);
                        fs.Write(bytes, 0, bytes.Length);
                        return;
                    }
                    catch (IOException) { Thread.Sleep(20); }
                }
            }
        }
        catch { }
    }

    // ---- what may be written about an address

    /// <summary>
    /// An address safe to log: scheme, host and path, and of the query only the names (never the values), except for the few values of
    /// a signed video address that explain a failure: <c>ip</c> (the address it was signed for), <c>expire</c>, <c>c</c> (the player
    /// client that made it), <c>itag</c> and <c>mime</c>.
    /// </summary>
    public static string Url(string? url)
    {
        if (string.IsNullOrEmpty(url)) return "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return url.Length > 80 ? url[..80] + "..." : url;
        var path = u.AbsolutePath.Length > 80 ? u.AbsolutePath[..80] + "..." : u.AbsolutePath;
        var sb = new StringBuilder(u.Scheme).Append("://").Append(u.Host).Append(path);
        if (u.Query.Length > 1)
        {
            var parts = new List<string>();
            foreach (var p in u.Query[1..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = p.IndexOf('=');
                var name = eq < 0 ? p : p[..eq];
                parts.Add(name is "ip" or "expire" or "c" or "itag" or "mime" && eq >= 0 ? p : name);
            }
            sb.Append('?').Append(string.Join('&', parts.Count > 14 ? parts.Take(14).Append("...") : parts));
        }
        return sb.ToString();
    }

    /// <summary>The exception as one short phrase: its type and message.</summary>
    public static string Err(Exception e) => e.GetType().Name + ": " + e.Message;
}
