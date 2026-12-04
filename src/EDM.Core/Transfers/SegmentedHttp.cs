using System.Buffers;
using System.Net;
using System.Net.Sockets;
using Microsoft.Win32.SafeHandles;

namespace EDM.Transfers;

sealed class ProbeResult
{
    public required HttpResponseMessage Response { get; init; }
    public required Uri FinalUri { get; init; }
    public long Total { get; init; } = -1;
    public bool Ranges { get; init; }
    /// <summary>The probe itself was answered with 206, so a later 200 to a Range request means the file changed.</summary>
    public bool RangeConfirmed { get; init; }
    public string? Validator { get; init; }
    public DateTimeOffset? LastModified { get; init; }
    public string? ContentType { get; init; }
}

/// <summary>What a job carries from one HTTP attempt to the next. The attempt reads it and clears what it used up.</summary>
sealed class HttpResume
{
    /// <summary>Ask without Range: a range request was answered with the whole file by a server that never confirmed ranges.</summary>
    public bool ForceSingle;
    /// <summary>Ignore any partial: the file changed under the last attempt. Cleared when an attempt starts fresh.</summary>
    public bool ForceFresh;
    /// <summary>The user's new link was verified to serve the same file: the next resume ignores that its validator (ETag) differs. Cleared once a resume decision used it.</summary>
    public bool TrustSource;
}

/// <summary>
/// One attempt at a plain HTTP file. The first request is
/// "Range: bytes=0-" and doubles as the probe and as connection #1; the file is cut into segments that are fetched
/// with ranged GETs over keep-alive connections; when a connection runs out of work it splits the biggest remaining
/// segment and the old owner's range end is pulled back to the split point; servers that push back (429/503) reduce
/// the connection count. The attempt decides between resuming the workspace's partial and starting fresh, checks the
/// disk space, creates the part sparse, runs rounds of workers until every segment is done, and commits the part.
/// <see cref="RangeNotSupportedException"/> and <see cref="FileChangedException"/> ask the job for another attempt.
/// </summary>
/// <param name="guard">Called when the partial would be thrown away because the source changed (<see cref="SourceProblem"/>); throws when the job must not do that silently.</param>
/// <param name="stallTimeout">A read that brings no bytes for this long is dropped and retried like a broken connection.</param>
sealed class SegmentedHttp(IJobRun run, HttpResume resume, Action<SourceProblem> guard, TimeSpan stallTimeout)
{
    const long MinSplit = 256 * 1024;
    const int BufferSize = 256 * 1024;
    const int MaxRoundsWithoutProgress = 5;
    /// <summary>How long the probe waits for the response headers before it counts as a network error.</summary>
    static readonly TimeSpan ProbeHeadersTimeout = TimeSpan.FromSeconds(30);
    /// <summary>Wait before a failing connection retries, see <see cref="RetryDelay"/>. Fields so tests can shorten them.</summary>
    internal static TimeSpan RetryDelayBase = TimeSpan.FromMilliseconds(300), RetryDelayCap = TimeSpan.FromSeconds(5);
    /// <summary>
    /// Wait before the probe asks again after a 403, doubling per refusal (<see cref="ProbeForbiddenRetries"/> times). Video CDNs
    /// (googlevideo.com) refuse a link for its first seconds and then serve the same link. A field so tests can shorten it.
    /// </summary>
    internal static TimeSpan ProbeForbiddenDelay = TimeSpan.FromSeconds(1);
    const int ProbeForbiddenRetries = 3;

    /// <summary>
    /// Wait before retry number <paramref name="fails"/> (1-based, counted since the connection last brought bytes).
    /// The first retry goes at once: a connection cut after progress is the common case (flaky servers, servers that
    /// cap bytes per connection) and resumes from its cursor; waiting there leaves the connection idle. Failures in a
    /// row without progress then wait <see cref="RetryDelayBase"/> x 2^fails, up to <see cref="RetryDelayCap"/>.
    /// </summary>
    internal static TimeSpan RetryDelay(int fails) =>
        fails <= 1 ? TimeSpan.Zero
        : TimeSpan.FromMilliseconds(Math.Min(RetryDelayCap.TotalMilliseconds, RetryDelayBase.TotalMilliseconds * (1 << Math.Min(fails, 20))));

    int _active, _cap = int.MaxValue;
    volatile bool _skipValidator;
    string? _lastError;

    /// <summary>The server gave no length and the body was close-delimited (HTTP/1.x, no chunking): a dropped connection looks like a clean end, so the file may be truncated.</summary>
    public bool SizeUnverified { get; private set; }

    // ------------------------------------------------------------------ probe
    /// <summary>The first request for <paramref name="rq"/>: "Range: bytes=0-" unless <paramref name="forceSingle"/>. Retries network errors, 5xx, 403 and a server that sends no headers a few times.</summary>
    public static async Task<ProbeResult> ProbeAsync(DownloadRequest rq, bool forceSingle, CancellationToken ct)
    {
        for (int attempt = 0, refused = 0; ; )
        {
            try { return await ProbeOnceAsync(rq, forceSingle, ct).ConfigureAwait(false); }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Forbidden && refused < ProbeForbiddenRetries && !ct.IsCancellationRequested)
            {
                var wait = ProbeForbiddenDelay * (1 << refused++);
                Log.Write("http", $"probe refused with 403 ({refused} of {ProbeForbiddenRetries}), trying again in {wait.TotalSeconds:0.#} s");
                await Task.Delay(wait, ct).ConfigureAwait(false);
            }
            catch (Exception e) when (attempt < 3 && !ct.IsCancellationRequested
                && (e is IOException or HttpRequestException { StatusCode: null } or TaskCanceledException
                    || e is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError }))
            {
                Log.Write("http", $"probe attempt {attempt + 1} failed ({Log.Err(e)}), trying again");
                await Task.Delay(500 * (1 << attempt++), ct).ConfigureAwait(false);
            }
        }
    }

    static async Task<ProbeResult> ProbeOnceAsync(DownloadRequest rq, bool forceSingle, CancellationToken ct)
    {
        for (bool withRange = !forceSingle; ; withRange = false)
        {
            using var req = withRange ? Http.Build(rq, rq.Url, from: 0) : Http.Build(rq, rq.Url);
            HttpResponseMessage resp;
            // the limit covers the headers only: the body is read later, by the first connection
            using (var headers = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                headers.CancelAfter(ProbeHeadersTimeout);
                try { resp = await Http.SendAsync(req, headers.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                { throw new IOException($"no answer from {req.RequestUri!.Host} within {ProbeHeadersTimeout.TotalSeconds:0} s"); }
            }
            if (withRange && resp.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable or HttpStatusCode.BadRequest)
            { resp.Dispose(); continue; } // some servers choke on Range; ask plainly (also covers empty files)
            if (!resp.IsSuccessStatusCode)
            {
                var code = resp.StatusCode;
                await Http.LogRefusalAsync("probe", resp).ConfigureAwait(false);
                resp.Dispose();
                throw new HttpRequestException($"HTTP {(int)code}", null, code);
            }
            var h = resp.Content.Headers;
            long total = -1; bool ranges;
            bool confirmed = resp.StatusCode == HttpStatusCode.PartialContent;
            if (confirmed)
            {
                total = h.ContentRange?.Length ?? -1;
                ranges = total > 0;
            }
            else
            {
                total = h.ContentLength ?? -1;
                ranges = !forceSingle && total > 0
                    && resp.Headers.AcceptRanges.Contains("bytes", StringComparer.OrdinalIgnoreCase);
            }
            var etag = resp.Headers.ETag;
            Log.Write("http", $"probe {(int)resp.StatusCode} {Log.Url(rq.Url)} -> {Log.Url((resp.RequestMessage?.RequestUri ?? new Uri(rq.Url)).ToString())}, size {total}, ranges {ranges}, type {h.ContentType?.MediaType}");
            return new ProbeResult
            {
                Response = resp,
                FinalUri = resp.RequestMessage?.RequestUri ?? new Uri(rq.Url),
                Total = total,
                Ranges = ranges,
                RangeConfirmed = confirmed && ranges,
                Validator = etag is { IsWeak: false } ? etag.ToString() : h.LastModified?.ToString("R"),
                LastModified = h.LastModified,
                ContentType = h.ContentType?.MediaType,
            };
        }
    }

    // ------------------------------------------------------------- all bytes in, rename missing
    /// <summary>
    /// Every byte is already in the part file but the rename to the final name never happened (the app died, or the
    /// disk was busy, in between): rename now and skip the network. See <see cref="DownloadWorkspace.CompletePart"/> and <see cref="DownloadWorkspace.CommitPart"/>.
    /// </summary>
    public static bool TryCommitComplete(IJobRun run)
    {
        if (run.FilePath == null || File.Exists(run.FilePath)) return false;
        var ws = DownloadWorkspace.Open(run.FilePath);
        var s = ws.CompletePart();
        if (s == null) return false;
        run.Adopt(ws);
        run.SetTotal(Track.Video, s.Total);
        run.Report(Track.Video, s.Total);
        run.BeginFinishing();
        Sparse.Set(ws.Part, false);
        ws.CommitPart();
        if (run.Config.UseServerFileTime && s.LastModified is { } lm)
            try { File.SetLastWriteTimeUtc(ws.FinalPath, lm.UtcDateTime); } catch { }
        return true;
    }

    // --------------------------------------------------------------- main flow
    /// <summary>Downloads the file <paramref name="probe"/> answered for. Takes ownership of the probe's response.</summary>
    public async Task RunAsync(ProbeResult probe)
    {
        var rq = run.Request; var cfg = run.Config; var ct = run.Token;
        var keepProbe = true;
        try
        {
            // a big partial and the link now answers with a web page: do not overwrite the partial with it, let the user find a fresh link
            if (probe.ContentType is { } mt && mt.Equals("text/html", StringComparison.OrdinalIgnoreCase)
                && run.FilePath != null && !Path.GetExtension(run.FilePath).Equals(".html", StringComparison.OrdinalIgnoreCase)
                && !Path.GetExtension(run.FilePath).Equals(".htm", StringComparison.OrdinalIgnoreCase))
                guard(SourceProblem.WebPage);

            var name = Naming.FromResponse(probe.Response, probe.FinalUri, rq.FileName, rq.FileStem);
            var dir = rq.OutputDir ?? cfg.DownloadDir;

            // ---- resume (same job, or the same URL fetched again) or fresh start
            DownloadWorkspace? ws = null; PartCheckpoint? saved = null;
            // a new job never takes over the partial of another job that is running under the same name
            if (!resume.ForceFresh && (run.FilePath != null || !DownloadWorkspace.IsReserved(Path.Combine(dir, name))))
            {
                var candidate = DownloadWorkspace.Open(run.FilePath ?? Path.Combine(dir, name));
                saved = candidate.ResumablePart(probe, run.FilePath != null || rq.PrivateWorkDir, resume.TrustSource, out var changed);
                resume.TrustSource = false;
                if (saved != null) ws = candidate;
                else if (changed) guard(SourceProblem.FileChanged);
            }
            if (saved == null)
            {
                if (run.FilePath != null) DownloadWorkspace.Open(run.FilePath).DeleteTemp(); // stale partial of an earlier attempt
                resume.ForceFresh = false;
                ws = DownloadWorkspace.Create(dir, name);
            }
            var finalPath = ws!.FinalPath; var part = ws.Part;
            run.Adopt(ws);
            run.SetTotal(Track.Video, probe.Total);

            CheckDiskSpace(finalPath, probe.Total, saved?.Done ?? 0);

            int want = Http.ConnectionsFor(cfg, rq, probe.FinalUri.Host);
            if (!probe.Ranges) want = 1;
            Log.Write("job", $"{finalPath}: {probe.Total} bytes, {want} connection(s){(saved != null ? ", resuming" : "")}");

            SegmentTable table;
            if (!probe.Ranges)
            {
                table = new SegmentTable(MinSplit, canSplit: false);
                table.Add(0, probe.Total > 0 ? probe.Total : long.MaxValue, 0);
            }
            else if (saved != null)
            {
                table = new SegmentTable(MinSplit, canSplit: true);
                foreach (var s in saved.Segments) table.Add(s.Start, s.End, s.Pos);
            }
            else table = SegmentTable.Even(probe.Total, want, MinSplit);
            run.ShowTrack(Track.Video, new TrackView(table.Snapshot, () => Volatile.Read(ref _active)));
            run.Report(Track.Video, table.Downloaded); // what a resume already has

            if (saved == null && probe.Ranges) CreateSparse(part, probe.Total);
            SafeFileHandle handle;
            try
            {
                handle = File.OpenHandle(part, probe.Ranges ? FileMode.Open : FileMode.Create, FileAccess.Write,
                    FileShare.Read | FileShare.Delete, FileOptions.Asynchronous);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new FatalDownloadException("cannot open " + part + ": " + e.Message, e); }

            using (handle)
            {
                run.BeginDownloading();
                using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var rt = runCts.Token;
                var ctx = new Ctx(table, handle, probe);

                // probe response == connection #1 for segment 0 when it starts at byte 0
                Segment? first = null;
                var s0 = table.Segments.FirstOrDefault(s => s.Start == 0 && s.Pos == 0 && !s.Done);
                if (s0 != null) { table.Pin(s0); first = s0; } else probe.Response.Dispose();
                keepProbe = false;
                HttpResponseMessage? preResp = first != null ? probe.Response : null;

                var ticker = probe.Ranges ? Task.Run(() => CheckpointLoopAsync(table, probe, handle, ws, rt), CancellationToken.None) : Task.CompletedTask;
                _cap = want;
                int noProgress = 0; long lastDone = table.Downloaded;
                try
                {
                    while (true)
                    {
                        _lastError = null;
                        int n = Math.Max(1, Math.Min(want, _cap));
                        var workers = new List<Task>();
                        for (int i = 0; i < n; i++)
                        {
                            int idx = i;
                            var seg = idx == 0 ? first : null; var pre = idx == 0 ? preResp : null;
                            workers.Add(Task.Run(() => WorkerAsync(idx, ctx, seg, pre, runCts, rt), CancellationToken.None));
                        }
                        first = null; preResp = null;
                        try { await Task.WhenAll(workers).ConfigureAwait(false); }
                        catch { runCts.Cancel(); await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }))).ConfigureAwait(false); throw; }
                        if (table.AllDone) break;
                        ct.ThrowIfCancellationRequested();
                        long now = table.Downloaded;
                        if (now > lastDone) noProgress = 0;
                        else if (++noProgress >= MaxRoundsWithoutProgress)
                            throw new RetryExhaustedException(_lastError ?? "download stalled: server stopped sending data");
                        lastDone = now;
                        await Task.Delay(Math.Min(10_000, 1000 * (1 + noProgress)), ct).ConfigureAwait(false);
                    }
                }
                finally { runCts.Cancel(); try { await ticker.ConfigureAwait(false); } catch { } }
                ct.ThrowIfCancellationRequested();

                if (!probe.Ranges && probe.Total <= 0) RandomAccess.SetLength(handle, table.Segments[0].Pos);
                long got = probe.Ranges ? probe.Total : table.Segments[0].Pos;
                run.Report(Track.Video, got);
                if (probe.Total <= 0) run.SetTotal(Track.Video, got);
                run.ShowTrack(Track.Video, null);
                run.BeginFinishing();
                try { RandomAccess.FlushToDisk(handle); } catch { }
            }
            if (probe.Ranges) Sparse.Set(part, false);
            ws.CommitPart();
            if (cfg.UseServerFileTime && probe.LastModified is { } lm)
                try { File.SetLastWriteTimeUtc(finalPath, lm.UtcDateTime); } catch { }
        }
        finally { if (keepProbe) probe.Response.Dispose(); }
    }

    /// <summary>Fails before the download starts when the volume lacks room for what is still missing.</summary>
    static void CheckDiskSpace(string finalPath, long total, long already)
    {
        if (total <= 0) return;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(finalPath));
            if (root != null && !root.StartsWith(@"\\"))
            {
                long free = new DriveInfo(root).AvailableFreeSpace, need = total - already;
                if (free < need + (1 << 20))
                    throw new InsufficientSpaceException($"not enough disk space on {root}: need {JobText.Size(need)}, free {JobText.Size(free)}");
            }
        }
        catch (InsufficientSpaceException) { throw; }
        catch { /* unknown volume type: skip the check */ }
    }

    /// <summary>Fresh ranged download: creates the part sparse at full size, so far-away writes don't make NTFS zero-fill the gap.</summary>
    static void CreateSparse(string part, long total)
    {
        try
        {
            using var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            Sparse.Set(fs.SafeFileHandle, true);
            fs.SetLength(total);
        }
        catch (IOException e) { throw new FatalDownloadException("cannot create " + part + ": " + e.Message, e); }
        catch (UnauthorizedAccessException e) { throw new FatalDownloadException("cannot create " + part + ": " + e.Message, e); }
    }

    sealed record Ctx(SegmentTable Table, SafeFileHandle Handle, ProbeResult Probe);

    // ------------------------------------------------------------- checkpoint
    /// <summary>Saves the segment table every few seconds while the download runs, and once more when it stops.</summary>
    static async Task CheckpointLoopAsync(SegmentTable table, ProbeResult probe, SafeFileHandle handle, DownloadWorkspace ws, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(3000, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
            Save(table, probe, handle, ws);
        }
        Save(table, probe, handle, ws);
    }

    static void Save(SegmentTable table, ProbeResult probe, SafeFileHandle handle, DownloadWorkspace ws) =>
        ws.SavePart(new PartCheckpoint
        {
            Url = probe.FinalUri.ToString(), Total = probe.Total, Validator = probe.Validator, LastModified = probe.LastModified,
            // one consistent view: a split between reading two segments would leave a gap in the saved ranges
            Segments = table.Snapshot().Select(s => new PartRange { Start = s.Start, Pos = s.Pos, End = s.End }).ToList(),
        }, handle);

    // ----------------------------------------------------------------- worker
    async Task WorkerAsync(int idx, Ctx c, Segment? pinned, HttpResponseMessage? pre, CancellationTokenSource runCts, CancellationToken ct)
    {
        Interlocked.Increment(ref _active);
        Segment? seg = null;
        try
        {
            seg = pinned ?? c.Table.Acquire();
            while (seg != null && !ct.IsCancellationRequested)
            {
                try { await DownloadSegmentAsync(idx, seg, c, pre, ct).ConfigureAwait(false); }
                catch (ThrottledException) when (idx > 0) { Log.Write("http", $"connection {idx} throttled, connection cap lowered"); ShrinkCap(); return; } // server dislikes this many connections
                // the probe got through, so a refusal of an extra connection, or of any connection while another one still
                // downloads, is a per-connection cap that answers 403/4xx (a server may still count a connection the client just
                // dropped); the connections left take over its segments, and a refusal of the only one fails the job
                catch (HttpRequestException e) when (e.StatusCode != null && (idx > 0 || Volatile.Read(ref _active) > 1))
                { _lastError = e.Message; Log.Write("http", $"connection {idx} refused ({e.Message}), connection cap lowered"); ShrinkCap(); return; }
                catch (RetryExhaustedException e) { _lastError = e.Message; return; }
                pre?.Dispose(); pre = null;
                c.Table.Release(seg);
                seg = c.Table.Acquire();
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception) { runCts.Cancel(); throw; }
        finally
        {
            Interlocked.Decrement(ref _active);
            pre?.Dispose();
            if (seg != null) c.Table.Release(seg);
        }
    }

    void ShrinkCap()
    {
        int active = Volatile.Read(ref _active);
        int cur = Volatile.Read(ref _cap);
        Volatile.Write(ref _cap, Math.Max(1, Math.Min(cur, active) - 1));
    }

    async Task DownloadSegmentAsync(int idx, Segment seg, Ctx c, HttpResponseMessage? pre, CancellationToken ct)
    {
        var rq = run.Request;
        var buf = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            int fails = 0;
            long best = seg.Pos; // furthest position reached: a non-ranged restart at 0 must not count as progress
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (seg.Done) return;
                long startPos = seg.Pos;
                HttpResponseMessage? resp = pre; pre = null;
                // one watchdog per attempt: it limits the wait for the response headers as well as every read
                using var watch = new StallWatch(ct, stallTimeout);
                bool sentValidator = false;
                try
                {
                    if (resp == null)
                    {
                        if (!c.Probe.Ranges && startPos > 0)
                        {
                            // A request without Range restarts the body at byte 0: never write it at Pos > 0.
                            if (seg.Start != 0) throw new FatalDownloadException("server does not support ranges");
                            c.Table.SetPos(seg, 0); startPos = 0;
                        }
                        long end = seg.End;
                        long? to = c.Probe.Ranges && end != long.MaxValue && end < c.Probe.Total ? end - 1 : null;
                        var validator = _skipValidator ? null : c.Probe.Validator;
                        sentValidator = validator != null;
                        using var req = c.Probe.Ranges
                            ? Http.Build(rq, c.Probe.FinalUri.ToString(), startPos, to, validator)
                            : Http.Build(rq, c.Probe.FinalUri.ToString());
                        watch.Arm();
                        resp = await Http.SendAsync(req, watch.Token).ConfigureAwait(false);
                        watch.Disarm();
                        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                        {
                            var ra = resp.Headers.RetryAfter?.Delta;
                            var code = resp.StatusCode; resp.Dispose(); resp = null;
                            throw new ThrottledException(code, ra);
                        }
                        if (resp.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                        {
                            resp.Dispose(); resp = null;
                            if (startPos >= c.Probe.Total) { c.Table.SetEnd(seg, Math.Min(seg.End, startPos)); return; }
                            throw new FileChangedException();
                        }
                        if (!resp.IsSuccessStatusCode)
                        {
                            var code = resp.StatusCode;
                            await Http.LogRefusalAsync($"connection {idx} at {startPos}", resp).ConfigureAwait(false);
                            resp.Dispose(); resp = null;
                            if ((int)code >= 500) throw new IOException($"HTTP {(int)code}");
                            throw new HttpRequestException($"HTTP {(int)code}", null, code);
                        }
                        if (c.Probe.Ranges)
                        {
                            if (resp.StatusCode == HttpStatusCode.PartialContent)
                            {
                                var cr = resp.Content.Headers.ContentRange;
                                if (cr?.From != startPos) throw new IOException("server returned a different range");
                                if (cr.Length is { } len && len != c.Probe.Total) throw new FileChangedException();
                            }
                            // 200 to "Range + If-Range" after a 206 probe: the validator no longer matches. A CDN whose edges give the
                            // same file different ETags does that too, so when the size still matches the validator is dropped
                            // and the request repeated (Content-Range's length is still checked). Otherwise the file was
                            // replaced -> start over, also at byte 0, where the new file's body would land beside the old bytes
                            else if (c.Probe.RangeConfirmed)
                            {
                                // only a request that carried the validator can be refused for it (others in flight when the flag was set did)
                                if (!sentValidator || resp.Content.Headers.ContentLength != c.Probe.Total) throw new FileChangedException();
                                Log.Write("http", $"connection {idx}: validator {c.Probe.Validator} not accepted but the size matches, requests go without it");
                                _skipValidator = true;
                                resp.Dispose(); resp = null;
                                continue;
                            }
                            // the probe never got a 206, so we can't tell: assume the server just ignores ranges
                            else if (startPos > 0) throw new RangeNotSupportedException();
                            else if (resp.Content.Headers.ContentLength is { } cl && cl != c.Probe.Total) throw new FileChangedException();
                        }
                    }
                    await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                    while (true)
                    {
                        long pos = seg.Pos, end = seg.End;
                        if (pos >= end) return;
                        int want = (int)Math.Min(buf.Length, end - pos);
                        int got = 0;
                        while (got < want)
                        {
                            watch.Arm();
                            int n = await stream.ReadAsync(buf.AsMemory(got, want - got), watch.Token).ConfigureAwait(false);
                            watch.Disarm();
                            if (n == 0) break;
                            got += n;
                            await run.Limiter.WaitAsync(n, ct).ConfigureAwait(false);
                        }
                        end = seg.End; // may have been pulled back by a split while we were reading
                        long usable = Math.Min(got, end - pos);
                        if (usable > 0)
                        {
                            try { await RandomAccess.WriteAsync(c.Handle, buf.AsMemory(0, (int)usable), pos, ct).ConfigureAwait(false); }
                            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                            { throw new FatalDownloadException("write failed: " + e.Message, e); }
                            c.Table.SetPos(seg, pos + usable);
                            run.Report(Track.Video, c.Table.Downloaded);
                            if (seg.Pos > best) { best = seg.Pos; fails = 0; }
                        }
                        if (got < want)
                        {
                            if (seg.End == long.MaxValue)
                            {
                                // unknown length: EOF is the end. A chunked body throws when cut short; a close-delimited one cannot be told apart.
                                if (resp.Content.Headers.ContentLength == null && resp.Headers.TransferEncodingChunked != true) SizeUnverified = true;
                                c.Table.SetEnd(seg, seg.Pos); return;
                            }
                            if (seg.Pos < seg.End) throw new IOException("connection closed early");
                            return;
                        }
                        if (usable < got) return; // segment was split under us
                    }
                }
                catch (ThrottledException t) when (idx == 0)
                {
                    Log.Write("http", $"server throttles (connection {idx}, attempt {fails + 1}): {t.Message}");
                    await Task.Delay(t.RetryAfter ?? TimeSpan.FromSeconds(2 + fails), ct).ConfigureAwait(false);
                    if (++fails > 20) throw new RetryExhaustedException("server keeps refusing: " + t.Message, t);
                }
                catch (Exception e) when (e is IOException or HttpRequestException or OperationCanceledException or SocketException
                    && !ct.IsCancellationRequested && !(e is HttpRequestException { StatusCode: not null }))
                {
                    if (seg.Pos > best) { best = seg.Pos; fails = 0; }
                    Log.Write("http", $"connection {idx} failed at {seg.Pos} (attempt {fails + 1} of 9): {Log.Err(e)}");
                    if (++fails > 8) throw new RetryExhaustedException($"giving up after repeated errors: {e.Message}", e);
                    var delay = RetryDelay(fails);
                    if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                finally { resp?.Dispose(); }
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buf); }
    }
}
