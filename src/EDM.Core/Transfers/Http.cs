using System.Net;
using System.Net.Sockets;
using System.Text;

namespace EDM.Transfers;

static class Http
{
    public const string DefaultUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36";

    /// <summary>
    /// One shared pool. It speaks HTTP/1.1 with keep-alive so every
    /// worker gets its own TCP connection (HTTP/2 would multiplex everything on one) and a finished
    /// segment's connection is reused by the next Range request.
    /// </summary>
    public static readonly HttpClient Client = Create();

    static HttpClient Create()
    {
        var h = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None, // byte offsets must match the wire
            UseCookies = false,
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10,
            MaxConnectionsPerServer = int.MaxValue,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
            ConnectTimeout = TimeSpan.FromSeconds(20),
            ConnectCallback = async (ctx, ct) =>
            {
                var s = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true, ReceiveBufferSize = 1 << 20 };
                try
                {
                    await s.ConnectAsync(ctx.DnsEndPoint, ct).ConfigureAwait(false);
                    // which address family and local address a connection used: a signed address is only valid for the address it was signed for
                    Log.Write("http", $"connected {ctx.DnsEndPoint.Host} -> {s.RemoteEndPoint} from {s.LocalEndPoint}");
                    return new NetworkStream(s, ownsSocket: true);
                }
                catch (Exception e) { Log.Write("http", $"connect to {ctx.DnsEndPoint.Host}:{ctx.DnsEndPoint.Port} failed: {Log.Err(e)}"); s.Dispose(); throw; }
            },
        };
        return new HttpClient(h, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Connections for a download from <paramref name="host"/>: the request's own count when it sets one, else the host's setting.</summary>
    public static int ConnectionsFor(AppConfig cfg, DownloadRequest r, string host) =>
        r.Connections > 0 ? AppConfig.Clamp(r.Connections) : cfg.ConnectionsFor(host);

    /// <summary>
    /// A GET for <paramref name="url"/> with the request's headers. Credentials in a URL (http://user:pass@host/) become a Basic
    /// Authorization header and are left out of the address (IDM supports this too). The address of a later request (the probe's
    /// final address, a playlist's segment) has them stripped, so the credentials of <see cref="DownloadRequest.Url"/> go to every
    /// request for the same scheme, host and port, and never to another host a redirect led to.
    /// </summary>
    public static HttpRequestMessage Build(DownloadRequest r, string url, long? from = null, long? toInclusive = null,
        string? ifRange = null)
    {
        var uri = new Uri(url);
        string? basic = Basic(uri);
        if (basic != null) uri = new UriBuilder(uri) { UserName = "", Password = "" }.Uri;
        else if (url != r.Url && Uri.TryCreate(r.Url, UriKind.Absolute, out var origin) && Basic(origin) is { } fromOrigin
            && Uri.Compare(origin, uri, UriComponents.SchemeAndServer, UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0)
            basic = fromOrigin;
        var m = new HttpRequestMessage(HttpMethod.Get, uri) { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
        m.Headers.TryAddWithoutValidation("User-Agent", r.UserAgent ?? DefaultUserAgent);
        m.Headers.TryAddWithoutValidation("Accept", "*/*");
        m.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        if (basic != null) m.Headers.TryAddWithoutValidation("Authorization", "Basic " + basic);
        if (!string.IsNullOrEmpty(r.Referrer)) m.Headers.TryAddWithoutValidation("Referer", r.Referrer);
        if (!string.IsNullOrEmpty(r.Cookie)) m.Headers.TryAddWithoutValidation("Cookie", r.Cookie);
        foreach (var (k, v) in r.Headers)
        {
            if (k.Equals("range", StringComparison.OrdinalIgnoreCase) || k.Equals("host", StringComparison.OrdinalIgnoreCase)
                || k.Equals("accept-encoding", StringComparison.OrdinalIgnoreCase)) continue;
            if (basic != null && k.Equals("authorization", StringComparison.OrdinalIgnoreCase)) continue;
            m.Headers.TryAddWithoutValidation(k, v);
        }
        if (from is { } f)
        {
            m.Headers.TryAddWithoutValidation("Range", toInclusive is { } t ? $"bytes={f}-{t}" : $"bytes={f}-");
            if (ifRange != null) m.Headers.TryAddWithoutValidation("If-Range", ifRange);
        }
        return m;
    }

    /// <summary>The Basic credentials of the user info in <paramref name="u"/>; null when it has none.</summary>
    static string? Basic(Uri u) =>
        string.IsNullOrEmpty(u.UserInfo) ? null : Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(u.UserInfo)));

    static readonly string[] Quiet = { "set-cookie" };

    /// <summary>
    /// Logs why a server refused a request: the status, the request's address (signature left out) and range, every response header
    /// and the first words of a text body. <paramref name="what"/> says which request it was. Never throws; the response stays usable.
    /// </summary>
    public static async Task LogRefusalAsync(string what, HttpResponseMessage resp)
    {
        try
        {
            var req = resp.RequestMessage;
            var heads = resp.Headers.Concat(resp.Content.Headers).Where(h => !Quiet.Contains(h.Key.ToLowerInvariant()))
                .Select(h => h.Key + ": " + Trunc(string.Join(",", h.Value), 80));
            string body = "";
            if (resp.Content.Headers.ContentType?.MediaType is string mt && (mt.StartsWith("text/") || mt.Contains("json") || mt.Contains("xml")))
            {
                using var cts = new CancellationTokenSource(2000);
                var buf = new byte[300];
                using var st = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
                body = Encoding.UTF8.GetString(buf, 0, await st.ReadAsync(buf, cts.Token).ConfigureAwait(false));
            }
            Log.Write("http", $"{what} refused: {(int)resp.StatusCode} {resp.ReasonPhrase}, {Log.Url(req?.RequestUri?.ToString())}, range {req?.Headers.Range?.ToString() ?? "none"}, referer {(req?.Headers.Referrer != null ? "yes" : "no")}, headers [{string.Join("; ", heads)}], body \"{Trunc(body, 300)}\"");
        }
        catch { }
    }

    static string Trunc(string s, int n) => (s.Length <= n ? s : s[..n] + "...").ReplaceLineEndings(" ");

    public static Task<HttpResponseMessage> SendAsync(HttpRequestMessage m, CancellationToken ct) =>
        Client.SendAsync(m, HttpCompletionOption.ResponseHeadersRead, ct);
}
