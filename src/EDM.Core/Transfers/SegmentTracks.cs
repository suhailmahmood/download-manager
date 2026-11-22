using System.Buffers;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;

namespace EDM.Transfers;

sealed class HlsKey { public string Uri = ""; public byte[]? Iv; }
sealed class MediaSegment
{
    public Uri Url = null!;
    public long? Offset, Length; // byte range within Url (HLS EXT-X-BYTERANGE, DASH range / mediaRange)
    public HlsKey? Key;
    public long Seq;
}
/// <summary>A segment's bytes in a buffer rented from <see cref="ArrayPool{T}.Shared"/>; <see cref="Return"/> gives it back.</summary>
readonly record struct Pooled(byte[] Array, int Length)
{
    public ReadOnlyMemory<byte> Memory => Array.AsMemory(0, Length);
    public void Return() => ArrayPool<byte>.Shared.Return(Array);
}

/// <summary>
/// One complete segment track (an ended HLS media playlist or a DASH representation) and the file it goes to.
/// <see cref="Source"/> names the playlist or representation, so a checkpoint is only resumed for the same track.
/// </summary>
sealed record SegmentTrack(Track Track, string File, string Source, MediaSegment? Init, IReadOnlyList<MediaSegment> Segments);

/// <summary>
/// Reports a segment track's bytes, and its estimated size (bytes so far scaled by segments done over segments
/// planned) so the fraction can advance. The estimate goes out at most every 250 ms and only when it moved by
/// more than 1%, because every size change notifies the job's listeners. The caller sets the final size once the
/// last segment is in.
/// </summary>
sealed class SegmentProgress(IJobRun run, Track track, int planned)
{
    static readonly long MinGap = Stopwatch.Frequency / 4;
    long _sent, _sentAt;

    public void Update(long bytes, int done)
    {
        run.Report(track, bytes);
        if (done <= 0 || done >= planned) return;
        long estimate = bytes * planned / done, now = Stopwatch.GetTimestamp();
        if (_sent > 0 && (now - _sentAt < MinGap || Math.Abs(estimate - _sent) * 100 <= _sent)) return;
        _sent = estimate; _sentAt = now;
        run.SetTotal(track, estimate, estimate: true);
    }
}

/// <summary>
/// The segment pipeline shared by HLS, DASH and video+audio pairs: fetches segments (decrypting AES-128 ones) with
/// parallel workers, appends them to a track's file in order with resumable checkpoints, and runs a download's tracks at once.
/// </summary>
static class SegmentTracks
{
    /// <summary>Upper bound on downloaded segment bytes waiting to be written, on top of the segments being fetched.</summary>
    const long MaxBuffered = 64L << 20;
    static readonly TimeSpan CheckpointEvery = TimeSpan.FromSeconds(2);

    /// <summary>Per-run decryption-key cache, shared by all batches and tracks of one download. A fetch that failed or was canceled is tried again by the next caller.</summary>
    internal sealed class KeyCache
    {
        readonly Dictionary<string, Task<byte[]>> _keys = new();
        public Task<byte[]> Get(DownloadRequest rq, string uri, CancellationToken ct)
        {
            lock (_keys)
            {
                if (!_keys.TryGetValue(uri, out var t) || t.IsFaulted || t.IsCanceled) _keys[uri] = t = FetchAsync(rq, new Uri(uri), null, null, ct);
                return t;
            }
        }
    }

    /// <summary>
    /// Downloads <paramref name="segs"/> with <paramref name="n"/> parallel workers and appends them to
    /// <paramref name="fs"/> strictly in order. Returns bytes written. <paramref name="progress"/> gets (bytes, segmentsDone)
    /// after each segment is written. At most 2n segments are in flight, and workers stop starting new ones while
    /// <see cref="MaxBuffered"/> bytes wait to be written (the segment the writer waits for always goes ahead).
    /// </summary>
    internal static async Task<long> BatchAsync(IJobRun run, IReadOnlyList<MediaSegment> segs, Stream fs,
        int n, KeyCache keys, Action<long, int> progress, CancellationToken ct)
    {
        if (segs.Count == 0) return 0;
        var rq = run.Request;
        var results = new TaskCompletionSource<Pooled>[segs.Count];
        for (int i = 0; i < results.Length; i++) results[i] = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var window = new SemaphoreSlim(n * 2);
        int next = -1, writing = 0;
        long buffered = 0;
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var wt = cts.Token;

        async Task<Pooled> Load(MediaSegment s, Decryptor dec)
        {
            var data = await FetchPooledAsync(rq, s.Url, s.Offset, s.Length, wt, run.Limiter).ConfigureAwait(false);
            try
            {
                if (s.Key != null)
                {
                    var k = await keys.Get(rq, s.Key.Uri, wt).ConfigureAwait(false);
                    data = data with { Length = dec.Decrypt(k, s.Key.Iv ?? SequenceIv(s.Seq), data.Array.AsSpan(0, data.Length)) };
                }
                return data;
            }
            catch { data.Return(); throw; }
        }

        async Task Worker()
        {
            using var dec = new Decryptor();
            while (true)
            {
                await window.WaitAsync(wt).ConfigureAwait(false);
                int i = Interlocked.Increment(ref next);
                if (i >= segs.Count) { window.Release(); return; }
                try
                {
                    while (true)
                    {
                        var signal = Volatile.Read(ref drained).Task; // taken before the check, so a write in between still wakes us
                        if (i == Volatile.Read(ref writing) || Interlocked.Read(ref buffered) < MaxBuffered) break;
                        await signal.WaitAsync(wt).ConfigureAwait(false);
                    }
                    var data = await Load(segs[i], dec).ConfigureAwait(false);
                    Interlocked.Add(ref buffered, data.Length);
                    results[i].SetResult(data);
                }
                // a fetch stopped because another one failed is not a failure of its own: the writer reports the one that was
                catch (OperationCanceledException) when (wt.IsCancellationRequested) { results[i].SetCanceled(); return; }
                catch (Exception e) { results[i].SetException(e); cts.Cancel(); return; }
            }
        }

        var workers = Enumerable.Range(0, n).Select(_ => Task.Run(Worker, CancellationToken.None)).ToArray();
        long written = 0;
        try
        {
            for (int i = 0; i < segs.Count; i++)
            {
                var data = await results[i].Task.WaitAsync(wt).ConfigureAwait(false);
                results[i] = null!;
                try { await fs.WriteAsync(data.Memory, wt).ConfigureAwait(false); }
                finally { Interlocked.Add(ref buffered, -data.Length); data.Return(); }
                written += data.Length;
                Volatile.Write(ref writing, i + 1);
                Interlocked.Exchange(ref drained, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
                window.Release();
                progress(written, i + 1);
            }
        }
        catch
        {
            cts.Cancel();
            try { await Task.WhenAll(workers).ConfigureAwait(false); } catch { }
            foreach (var r in results) if (r is { Task.IsCompletedSuccessfully: true }) r.Task.Result.Return(); // fetched, never written
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            foreach (var r in results) if (r is { Task.IsFaulted: true }) ExceptionDispatchInfo.Throw(r.Task.Exception!.InnerException!);
            throw;
        }
        await Task.WhenAll(workers).ConfigureAwait(false);
        return written;
    }

    /// <summary>
    /// Downloads a segment track to its file. When the file's checkpoint describes the same track, the file is cut
    /// back to the checkpoint's bytes and the download continues with the next segment; otherwise it starts over.
    /// The checkpoint is saved every few seconds and whenever the run ends (done, stopped or failed), so a pause or
    /// a retry continues where this run got to. A track that is already complete fetches nothing.
    /// While segments are still due, a checkpoint claims only bytes that are on disk: the file is flushed to disk
    /// before the checkpoint is written, in the background for the periodic saves so the writer never waits for
    /// the disk. The save after the last segment skips that flush, because the finished track is moved or merged
    /// next and flushing the whole file there would cost as much as the download's tail.
    /// </summary>
    internal static async Task TrackAsync(IJobRun run, DownloadWorkspace ws, SegmentTrack t, int n, KeyCache keys, CancellationToken ct)
    {
        var cp = ws.ResumableSegments(t);
        bool resumed = cp != null;
        if (!resumed) ws.DropSegments(t.File);
        cp ??= SegmentCheckpoint.For(t);
        var progress = new SegmentProgress(run, t.Track, t.Segments.Count);
        await using var fs = new FileStream(t.File, resumed ? FileMode.Open : FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.Asynchronous);
        var handle = fs.SafeFileHandle;
        if (resumed) { fs.SetLength(cp.Bytes); fs.Position = cp.Bytes; }
        progress.Update(cp.Bytes, cp.Done); // the first report: what earlier runs left
        if (!resumed)
        {
            if (t.Init != null)
            {
                var init = await FetchAsync(run.Request, t.Init.Url, t.Init.Offset, t.Init.Length, ct).ConfigureAwait(false);
                await fs.WriteAsync(init, ct).ConfigureAwait(false);
                cp.Bytes = init.Length;
                progress.Update(cp.Bytes, 0);
            }
            fs.Flush();
            ws.SaveSegments(t.File, cp, handle, dataToDisk: true);
        }
        long baseBytes = cp.Bytes; int baseDone = cp.Done;
        var rest = t.Segments.Skip(baseDone).ToList();
        var sinceSave = Stopwatch.StartNew();
        var saving = Task.CompletedTask;
        bool done = false;
        try
        {
            await BatchAsync(run, rest, fs, n, keys, (b, d) =>
            {
                cp.Bytes = baseBytes + b; cp.Done = baseDone + d;
                progress.Update(cp.Bytes, cp.Done);
                if (sinceSave.Elapsed >= CheckpointEvery && saving.IsCompleted)
                {
                    fs.Flush();
                    var snapshot = cp with { };
                    saving = Task.Run(() => ws.SaveSegments(t.File, snapshot, handle, dataToDisk: true));
                    sinceSave.Restart();
                }
            }, ct).ConfigureAwait(false);
            done = true;
        }
        finally
        {
            await saving.ConfigureAwait(false);
            if (rest.Count > 0)
            {
                bool flushed = true;
                try { fs.Flush(); } catch { flushed = false; } // unwritten bytes: the older checkpoint stays
                if (flushed) ws.SaveSegments(t.File, cp, handle, dataToDisk: !done);
            }
        }
        run.SetTotal(t.Track, cp.Bytes, estimate: true); // all segments are in: the estimate is the track's size
    }

    /// <summary>
    /// Runs the tracks of one download at once. When one fails the others are cancelled and the first failure is
    /// thrown; when <paramref name="ct"/> is cancelled (pause) that cancellation is thrown.
    /// </summary>
    internal static async Task RunTracksAsync(CancellationToken ct, params Func<CancellationToken, Task>[] tracks)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? first = null;
        async Task One(Func<CancellationToken, Task> track)
        {
            try { await track(cts.Token).ConfigureAwait(false); }
            catch (Exception e) { Interlocked.CompareExchange(ref first, e, null); cts.Cancel(); throw; }
        }
        var all = tracks.Select(One).ToArray();
        try { await Task.WhenAll(all).ConfigureAwait(false); }
        catch
        {
            ct.ThrowIfCancellationRequested();
            if (first != null) ExceptionDispatchInfo.Throw(first);
            throw;
        }
    }

    /// <summary>A request or a read that brings nothing for this long is dropped and tried again like a broken connection.</summary>
    static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Fetches a playlist, key or init segment (the byte range <paramref name="off"/>/<paramref name="len"/> when given).</summary>
    internal static async Task<byte[]> FetchAsync(DownloadRequest rq, Uri url, long? off, long? len, CancellationToken ct)
    {
        var data = await FetchPooledAsync(rq, url, off, len, ct).ConfigureAwait(false);
        try { return data.Memory.ToArray(); }
        finally { data.Return(); }
    }

    /// <summary>
    /// Fetches a segment into a buffer rented from the shared pool; the caller returns it. Retries network errors, stalls
    /// and 5xx a few times. The bytes pass <paramref name="limiter"/> read by read as they arrive, so a speed limit evens
    /// out the transfer instead of letting whole segments through at full speed.
    /// </summary>
    internal static async Task<Pooled> FetchPooledAsync(DownloadRequest rq, Uri url, long? off, long? len, CancellationToken ct, SpeedLimiter? limiter = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return await FetchOnceAsync(rq, url, off, len, limiter, ct).ConfigureAwait(false); }
            catch (Exception e) when (attempt < 5 && !ct.IsCancellationRequested
                && (e is IOException or HttpRequestException { StatusCode: null } or HttpRequestException { StatusCode: >= System.Net.HttpStatusCode.InternalServerError }))
            {
                await Task.Delay(300 * (1 << attempt), ct).ConfigureAwait(false);
            }
        }
    }

    static async Task<Pooled> FetchOnceAsync(DownloadRequest rq, Uri url, long? off, long? len, SpeedLimiter? limiter, CancellationToken ct)
    {
        using var watch = new StallWatch(ct, StallTimeout);
        try
        {
            using var req = off is { } o
                ? Http.Build(rq, url.ToString(), o, len is { } l ? o + l - 1 : null)
                : Http.Build(rq, url.ToString());
            watch.Arm();
            using var resp = await Http.SendAsync(req, watch.Token).ConfigureAwait(false);
            watch.Disarm();
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException($"HTTP {(int)resp.StatusCode} {resp.StatusCode} for {url}", null, resp.StatusCode);
            // a 200 to a range request is the whole resource: only usable when that is exactly the range asked for
            if (off is { } from && resp.StatusCode != System.Net.HttpStatusCode.PartialContent
                && (from != 0 || len != null && resp.Content.Headers.ContentLength != len))
                throw new InvalidDataException($"the server ignored the byte range asked for {url}");
            return await ReadPooledAsync(resp.Content, watch, limiter, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"no data from {url.Host} for {StallTimeout.TotalSeconds:0} s");
        }
    }

    /// <summary>
    /// Reads a body into one pooled buffer: sized by Content-Length when there is one, else grown by doubling. Every read
    /// is under <paramref name="watch"/>, and its bytes then pass <paramref name="limiter"/> (the wait is outside the watch).
    /// </summary>
    static async Task<Pooled> ReadPooledAsync(HttpContent content, StallWatch watch, SpeedLimiter? limiter, CancellationToken ct)
    {
        var pool = ArrayPool<byte>.Shared;
        long? cl = content.Headers.ContentLength;
        // one spare byte, so the read that finds the end does not have to grow the buffer
        var buf = pool.Rent(cl is >= 0 and < int.MaxValue - 1 ? (int)cl + 1 : 1 << 20);
        int len = 0;
        try
        {
            await using var s = await content.ReadAsStreamAsync(watch.Token).ConfigureAwait(false);
            while (true)
            {
                if (len == buf.Length)
                {
                    var bigger = pool.Rent(checked(buf.Length * 2));
                    Buffer.BlockCopy(buf, 0, bigger, 0, len);
                    pool.Return(buf); buf = bigger;
                }
                watch.Arm();
                int r = await s.ReadAsync(buf.AsMemory(len), watch.Token).ConfigureAwait(false);
                watch.Disarm();
                if (r == 0) return new Pooled(buf, len);
                len += r;
                if (limiter != null) await limiter.WaitAsync(r, ct).ConfigureAwait(false);
            }
        }
        catch { pool.Return(buf); throw; }
    }

    /// <summary>AES-128-CBC decryption of segments, in place, with one <see cref="Aes"/> that is re-keyed only when the key changes. Not thread-safe: one per worker.</summary>
    internal sealed class Decryptor : IDisposable
    {
        Aes? _aes; byte[]? _key;

        /// <summary>Decrypts <paramref name="data"/> in place; returns the plaintext length.</summary>
        public int Decrypt(byte[] key, byte[] iv, Span<byte> data)
        {
            _aes ??= Aes.Create();
            if (!ReferenceEquals(_key, key)) { _aes.Key = key; _key = key; }
            return _aes.DecryptCbc(data, iv, data, PaddingMode.PKCS7);
        }

        public void Dispose() => _aes?.Dispose();
    }

    /// <summary>IV of a segment without an explicit one: its media sequence number, big-endian.</summary>
    internal static byte[] SequenceIv(long seq)
    {
        var iv = new byte[16];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt64BigEndian(iv.AsSpan(8), (ulong)seq);
        return iv;
    }
}
