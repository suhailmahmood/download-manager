using System.Net.Http.Headers;
using System.Text;

namespace EDM.Downloads;

static class Naming
{
    static readonly Dictionary<string, string> ExtByMime = new(StringComparer.OrdinalIgnoreCase)
    {
        ["video/mp4"] = ".mp4", ["video/webm"] = ".webm", ["video/x-matroska"] = ".mkv", ["video/quicktime"] = ".mov",
        ["video/x-flv"] = ".flv", ["video/mp2t"] = ".ts", ["video/3gpp"] = ".3gp", ["audio/mpeg"] = ".mp3",
        ["audio/mp4"] = ".m4a", ["audio/webm"] = ".weba", ["audio/ogg"] = ".ogg", ["audio/wav"] = ".wav",
        ["application/zip"] = ".zip", ["application/pdf"] = ".pdf", ["application/x-7z-compressed"] = ".7z",
    };

    public static string Sanitize(string name)
    {
        var sb = new StringBuilder(name.Length);
        var bad = Path.GetInvalidFileNameChars();
        foreach (var c in name) sb.Append(Array.IndexOf(bad, c) >= 0 || c < 32 ? '_' : c);
        var s = sb.ToString().Trim().TrimEnd('.', ' ');
        if (s.Length > 180)
        {
            var ext = Path.GetExtension(s);
            if (ext.Length > 16) ext = ""; // not a real extension: just cut the name
            s = Cut(s[..^ext.Length], 180 - ext.Length).TrimEnd('.', ' ') + ext;
        }
        return s.Length == 0 ? "download" : Unreserve(s);
    }

    /// <summary>First text elements of <paramref name="s"/> that fit in <paramref name="max"/> chars (never splits a surrogate pair or an emoji).</summary>
    internal static string Cut(string s, int max)
    {
        if (s.Length <= max) return s;
        int len = 0;
        while (len < s.Length)
        {
            int next = System.Globalization.StringInfo.GetNextTextElementLength(s, len);
            if (len + next > max) break;
            len += next;
        }
        return s[..len];
    }

    /// <summary>Windows reserved device names (CON, NUL, COM1, ...) can't be file names, even with an extension.</summary>
    internal static string Unreserve(string s)
    {
        var stem = s.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        bool reserved = stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '0' and <= '9' or '¹' or '²' or '³');
        return reserved ? "_" + s : s;
    }

    /// <summary>The file's name: <paramref name="hint"/>, else the server's name for it, else the address's last segment; <paramref name="stem"/> replaces all but the extension of the last two.</summary>
    public static string FromResponse(HttpResponseMessage r, Uri finalUri, string? hint, string? stem = null)
    {
        string? name = hint;
        if (string.IsNullOrWhiteSpace(name))
        {
            try
            {
                var cd = r.Content.Headers.ContentDisposition;
                name = cd?.FileNameStar ?? cd?.FileName;
                if (name != null) name = name.Trim('"');
            }
            catch { name = null; }
        }
        if (string.IsNullOrWhiteSpace(name))
        {
            var seg = LastSegment(finalUri);
            if (seg.Length > 0) name = seg;
        }
        name = Sanitize(string.IsNullOrWhiteSpace(name) ? "download" : name);
        if (string.IsNullOrEmpty(Path.GetExtension(name)) && r.Content.Headers.ContentType?.MediaType is { } mt
            && ExtByMime.TryGetValue(mt, out var ext))
            name += ext;
        return string.IsNullOrWhiteSpace(hint) && !string.IsNullOrWhiteSpace(stem) ? Sanitize(stem + Extension(name)) : name;
    }

    static readonly string[] TarExt = { ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst" };

    /// <summary>The extension of <paramref name="name"/>, a compressed tar's two parts together (".tar.gz"); "" when it has none.</summary>
    public static string Extension(string name) =>
        TarExt.FirstOrDefault(e => name.EndsWith(e, StringComparison.OrdinalIgnoreCase) && name.Length > e.Length) is { } tar ? name[^tar.Length..] : Path.GetExtension(name);

    /// <summary>A typed file name without its extension, trimmed of the spaces and dots Windows drops from a name's end; null when nothing is left.</summary>
    public static string? Stem(string? typed) => typed?.Trim().TrimEnd('.', ' ') is { Length: > 0 } s ? s : null;

    /// <summary>The last segment of <paramref name="u"/>'s path, unescaped and without slashes ("dir" for <c>/dir/</c>); "" for the root.</summary>
    public static string LastSegment(Uri u) => Uri.UnescapeDataString(u.Segments.LastOrDefault()?.Trim('/') ?? "");
}
