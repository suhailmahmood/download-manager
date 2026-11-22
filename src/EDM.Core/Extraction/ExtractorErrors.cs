using System.Text.RegularExpressions;

namespace EDM.Extraction;

/// <summary>Turns a raw yt-dlp error line into a short message a normal user can act on.</summary>
public static class ExtractorErrors
{
    public readonly record struct Friendly(string Message, bool NeedsLogin);

    const string SignInMessage = "This video needs a signed-in session. Send it from the browser extension while logged in to the site.";

    const string DenoMessage = "Failed to fetch video info. Deno is missing. Download it in Settings > Tools > deno, then try again.";

    // Wording comes from yt-dlp's extractor/common.py (raise_login_required, raise_geo_restricted) and extractor/facebook.py.
    static readonly (string Pattern, string Message)[] Rules =
    {
        ("geo.restrict|not available from your location|not made this video available in your country|in your country",
            "This video is not available in your region."),
        ("Video unavailable|not available|has been removed|deleted|does not exist|404|no longer available|Unsupported URL",
            "This video is unavailable or the link is not supported."),
        ("HTTP Error 429|Too Many Requests|rate.limit",
            "The site is limiting requests right now. Wait a few minutes and try again."),
        ("Unable to download|timed out|Temporary failure|getaddrinfo|Connection (reset|refused)|Network is unreachable|SSL",
            "Could not reach the site. Check your internet connection and try again."),
    };

    /// <param name="anonymous">The attempt carried no login cookies. A page yt-dlp cannot parse is then most likely a login wall,
    /// so it counts as "needs login" and the caller retries with the browser's session.</param>
    /// <param name="noJsRuntime">yt-dlp warned that no JavaScript runtime was found. YouTube then answers with a bot check or "format not available" however good the login, so deno is named as the fix.</param>
    public static Friendly Describe(string rawLine, string outdatedNote, bool anonymous, bool noJsRuntime = false)
    {
        var (message, needsLogin, takesNote) = Classify(rawLine, anonymous, noJsRuntime);
        return new Friendly(takesNote ? message + outdatedNote : message, needsLogin);
    }

    /// <summary>As <see cref="Describe"/>, but <paramref name="outdatedNote"/> is asked for only when the message carries the note (finding it runs yt-dlp).</summary>
    public static async Task<Friendly> DescribeAsync(string rawLine, Func<Task<string>> outdatedNote, bool anonymous, bool noJsRuntime = false)
    {
        var (message, needsLogin, takesNote) = Classify(rawLine, anonymous, noJsRuntime);
        return new Friendly(takesNote ? message + await outdatedNote().ConfigureAwait(false) : message, needsLogin);
    }

    /// <summary>The message, whether it asks for a login, and whether an outdated yt-dlp could be the cause (the note then follows the message).</summary>
    static (string Message, bool NeedsLogin, bool TakesNote) Classify(string rawLine, bool anonymous, bool noJsRuntime)
    {
        if (noJsRuntime && Regex.IsMatch(rawLine, "sign in|bot|Requested format is not available|No video formats found|Unable to extract", RegexOptions.IgnoreCase))
            return (DenoMessage, false, false);
        if (Regex.IsMatch(rawLine, "registered users|must log in|sign in|log ?in|cookies|members|private (video|account)|age.restricted|confirm your age|authentication", RegexOptions.IgnoreCase))
            return (SignInMessage, true, false);
        if (Regex.IsMatch(rawLine, "Cannot parse data|Unable to extract|No video formats found|Requested format is not available", RegexOptions.IgnoreCase))
            return anonymous
                ? (SignInMessage, true, false)
                : ("EDM could not get this video. The site may have changed; try updating yt-dlp in Settings.", false, true);
        foreach (var (pattern, message) in Rules)
            if (Regex.IsMatch(rawLine, pattern, RegexOptions.IgnoreCase))
                return (message, false, true);
        return ("Something went wrong while reading this video.", false, true);
    }
}
