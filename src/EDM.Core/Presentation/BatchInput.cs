namespace EDM.Presentation;

/// <summary>What a batch adds: a numbered sequence built from a URL with a *, or a list of URLs pasted one per line.</summary>
public enum BatchKind { Range, List }

/// <summary>How the numbers of a sequence are zero-padded: to the longest number in the range, not at all, or to a typed length.</summary>
public enum BatchPadding { Auto, None, Custom }

/// <summary>
/// The batch window's rules, without UI types: the links a sequence or a pasted list stands for, what is wrong with the input,
/// and the count and site summaries shown under it.
/// </summary>
public static class BatchInput
{
    /// <summary>The most links one batch adds.</summary>
    public const int MaxCount = 5000;

    /// <summary>The non-empty lines of <paramref name="text"/>, trimmed, each once.</summary>
    public static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();

    /// <summary>
    /// The links of a pasted list. Null when the input is not usable yet, with the reason in <paramref name="error"/>
    /// ("" when there is nothing to complain about, such as an empty box).
    /// </summary>
    public static List<string>? Pasted(string text, out string? error)
    {
        error = null;
        var links = Lines(text);
        if (links.Count == 0) { error = ""; return null; }
        var bad = links.FirstOrDefault(l => !Intake.IsHttp(l));
        if (bad != null) { error = "Not a valid http(s) URL: " + bad; return null; }
        if (links.Count > MaxCount) { error = $"At most {MaxCount} URLs at once."; return null; }
        return links;
    }

    /// <summary>
    /// The links of a numbered sequence: <paramref name="pattern"/> with its * replaced by each number from <paramref name="from"/>
    /// to <paramref name="to"/>, zero-padded as <paramref name="padding"/> says (<paramref name="customLength"/> digits for Custom).
    /// Null when the input is not usable yet, with the reason in <paramref name="error"/> ("" for an empty pattern).
    /// </summary>
    public static List<string>? Sequence(string pattern, string from, string to, BatchPadding padding, string customLength, out string? error)
    {
        error = null;
        var pat = pattern.Trim();
        if (pat.Length == 0) { error = ""; return null; }
        if (!pat.Contains('*')) { error = "The URL needs a * where the number goes."; return null; }
        if (!long.TryParse(from, out var first) || !long.TryParse(to, out var last)) { error = "Enter the first and last number."; return null; }
        if (last < first) { error = "\"To\" must not be smaller than \"From\"."; return null; }
        if (last - first + 1 > MaxCount) { error = $"At most {MaxCount} URLs at once."; return null; }
        int len = padding switch
        {
            BatchPadding.None => 0,
            BatchPadding.Custom => int.TryParse(customLength, out var n) ? n : 0,
            _ => Math.Max(first.ToString().Length, last.ToString().Length), // pad to the longest number in the range
        };
        var list = new List<string>();
        for (var i = first; i <= last; i++) list.Add(pat.Replace("*", len > 0 ? i.ToString().PadLeft(len, '0') : i.ToString()));
        if (!Intake.IsHttp(list[0])) { error = "Enter a valid http(s) URL."; return null; }
        return list;
    }

    /// <summary>
    /// "No URLs yet", "1 URL" or "12 URLs"; for a list, also how many repeated lines were dropped
    /// ("12 URLs · 3 duplicates removed"), counted from the box's <paramref name="listText"/>.
    /// </summary>
    public static string Count(BatchKind kind, List<string>? links, string listText)
    {
        var text = links == null ? "No URLs yet" : links.Count == 1 ? "1 URL" : links.Count + " URLs";
        if (kind == BatchKind.List && links != null)
        {
            int dups = listText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length - links.Count;
            if (dups > 0) text += dups == 1 ? " · 1 duplicate removed" : $" · {dups} duplicates removed";
        }
        return text;
    }

    /// <summary>"youtube.com ×8, example.com ×4, +2 more": the hosts of the links, most frequent first.</summary>
    public static string Sites(List<string> links)
    {
        var hosts = links.Select(l => Uri.TryCreate(l, UriKind.Absolute, out var u) ? u.Host : "")
            .Where(h => h.Length > 0).Select(h => h.StartsWith("www.") ? h[4..] : h)
            .GroupBy(h => h).OrderByDescending(g => g.Count()).ToList();
        var shown = string.Join(", ", hosts.Take(3).Select(g => g.Count() == 1 ? g.Key : $"{g.Key} ×{g.Count()}"));
        return hosts.Count > 3 ? $"{shown}, +{hosts.Count - 3} more" : shown;
    }
}
