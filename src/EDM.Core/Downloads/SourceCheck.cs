using System.Net;

namespace EDM.Downloads;

/// <summary>Outcome of <see cref="SourceCheck.CompareAsync"/>.</summary>
/// <param name="Same">The URL serves the file the partial belongs to.</param>
/// <param name="Verified">Bytes were compared. False when the server gives no ranges, so only the size was compared.</param>
/// <param name="Name">File name the server offers now; null when the URL does not answer with a file (error, web page).</param>
/// <param name="Size">File size the server reports now; -1 when unknown.</param>
public readonly record struct SourceMatch(bool Same, bool Verified, string? Name = null, long Size = -1);

/// <summary>
/// Decides whether a new URL serves the same file as the partial of a failed job: the size must equal the job's size,
/// then a few pieces of the part file that are already downloaded are fetched again from the new URL and compared. A video+audio job is
/// checked per track, each against the partial of the nested job that fetches it (see <see cref="DownloadWorkspace.TrackJob"/>).
/// </summary>
static class SourceCheck
{
    const int SampleBytes = 64 * 1024;
    const int MaxSamples = 3;

    /// <summary>How long a whole comparison may take before it gives up. A field so tests can shorten it.</summary>
    internal static TimeSpan CheckTimeout = TimeSpan.FromSeconds(30);

    /// <exception cref="TimeoutException">The server did not answer within <see cref="CheckTimeout"/>.</exception>
    /// <exception cref="HttpRequestException">
    /// The server could not be reached, or answered with a passing error (5xx, 429); or, once the sizes match, it failed or refused
    /// (any error status) while the sampled pieces were fetched.
    /// </exception>
    public static async Task<SourceMatch> CompareAsync(DownloadJob job, DownloadRequest candidate, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(CheckTimeout);
        try { return await CompareCoreAsync(job, candidate, limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("the server did not answer in time");
        }
    }

    static Task<SourceMatch> CompareCoreAsync(DownloadJob job, DownloadRequest candidate, CancellationToken ct)
    {
        if (job.FilePath == null) return Task.FromResult(new SourceMatch(false, true));
        var ws = DownloadWorkspace.Open(job.FilePath);
        return job.Request.AudioUrl == null
            ? CompareFileAsync(ws, job.Total, candidate, candidate.Url, ct)
            : ComparePairAsync(ws, candidate, ct);
    }

    /// <summary>
    /// A video+audio job: each track whose partial is still in its nested job's workspace is compared with its own URL in the candidate
    /// (<see cref="DownloadRequest.Url"/>, <see cref="DownloadRequest.AudioUrl"/>). A track already complete or not begun has nothing to lose.
    /// </summary>
    static async Task<SourceMatch> ComparePairAsync(DownloadWorkspace ws, DownloadRequest candidate, CancellationToken ct)
    {
        var name = Path.GetFileName(ws.FinalPath);
        bool verified = true; int compared = 0;
        foreach (var (track, url) in new[] { (Track.Video, candidate.Url), (Track.Audio, candidate.AudioUrl) })
        {
            if (File.Exists(ws.TrackFile(track))) continue;
            var tw = ws.TrackJob(track);
            long total = tw.PartTotal();
            if (total <= 0 || tw.PartBytesDone() <= 0) continue;
            if (url == null) return new SourceMatch(false, true);
            var m = await CompareFileAsync(tw, total, candidate, url, ct).ConfigureAwait(false);
            if (!m.Same) return new SourceMatch(false, m.Verified, m.Name != null ? name : null);
            verified &= m.Verified; compared++;
        }
        // no partial to compare: nothing says it is the same file
        return compared > 0 ? new SourceMatch(true, verified, name) : new SourceMatch(false, true);
    }

    /// <summary>Whether <paramref name="url"/>, asked with <paramref name="candidate"/>'s login, serves the file of size <paramref name="size"/> whose part <paramref name="ws"/> holds.</summary>
    static async Task<SourceMatch> CompareFileAsync(DownloadWorkspace ws, long size, DownloadRequest candidate, string url, CancellationToken ct)
    {
        var diff = new SourceMatch(false, true);
        if (size <= 0) return diff; // an unknown size cannot be told equal

        long total; bool ranged; string name;
        using (var req = Http.Build(candidate, url, from: 0))
        using (var resp = await Http.SendAsync(req, ct).ConfigureAwait(false))
        {
            // a server error says nothing about the file: the check failed, which is not "different"
            if ((int)resp.StatusCode >= 500 || resp.StatusCode == HttpStatusCode.TooManyRequests)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.StatusCode}", null, resp.StatusCode);
            if (!resp.IsSuccessStatusCode) return diff;
            if (resp.Content.Headers.ContentType?.MediaType is "text/html") return diff;
            ranged = resp.StatusCode == HttpStatusCode.PartialContent;
            total = ranged ? resp.Content.Headers.ContentRange?.Length ?? -1 : resp.Content.Headers.ContentLength ?? -1;
            name = Naming.FromResponse(resp, resp.RequestMessage?.RequestUri ?? new Uri(url), candidate.FileName, candidate.FileStem);
        } // disposing without reading the body drops the connection: only the headers were needed
        diff = new SourceMatch(false, true, name, total);
        if (total != size) return diff;
        if (!ranged) return new SourceMatch(true, false, name, total);

        var samples = ws.PartSamples(MaxSamples, SampleBytes);
        // the pieces of the part file are read first: a part that cannot be read leaves the size as the only evidence
        var mine = new List<(long At, byte[] Bytes)>();
        try
        {
            using var local = File.OpenHandle(ws.Part, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (var (at, len) in samples)
            {
                var b = new byte[len];
                if (RandomAccess.Read(local, b, at) != len) return new SourceMatch(true, false, name, total);
                mine.Add((at, b));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new SourceMatch(true, false, name, total);
        }
        if (mine.Count == 0) return new SourceMatch(true, false, name, total);

        // a server or network error while fetching a piece is a failed check like one on the first request, never "same";
        // only a server that answers a range with something other than that range leaves the file unverified
        foreach (var (at, bytes) in mine)
        {
            using var req = Http.Build(candidate, url, at, at + bytes.Length - 1);
            using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.StatusCode}", null, resp.StatusCode);
            if (resp.StatusCode != HttpStatusCode.PartialContent || resp.Content.Headers.ContentRange?.From != at)
                return new SourceMatch(true, false, name, total);
            var theirs = await resp.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (theirs.Length != bytes.Length || !theirs.AsSpan().SequenceEqual(bytes)) return diff;
        }
        return new SourceMatch(true, true, name, total);
    }
}
