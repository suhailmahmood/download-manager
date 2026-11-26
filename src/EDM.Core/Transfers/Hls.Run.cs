namespace EDM.Transfers;

static partial class Hls
{
    public static async Task RunAsync(IJobRun run, string text, Uri baseUri)
    {
        var rq = run.Request; var cfg = run.Config; var ct = run.Token;
        var pl = Parse(text, baseUri);
        Uri? audioUri = null; // separate audio rendition (EXT-X-MEDIA), muxed with the video
        for (int depth = 0; pl.IsMaster; depth++)
        {
            var variant = pl.Select(rq.Quality ?? cfg.VideoQuality);
            if (variant == null || depth > 3) throw new InvalidDataException("HLS master playlist has no variants");
            audioUri ??= pl.AudioFor(variant);
            baseUri = variant.Url;
            pl = Parse(Text(await SegmentTracks.FetchAsync(rq, baseUri, null, null, ct).ConfigureAwait(false)), baseUri);
        }
        if (pl.Segments.Count == 0 && pl.Ended) throw new InvalidDataException("HLS playlist has no segments");
        if (!pl.Ended || audioUri == baseUri) audioUri = null; // live: recorded as one stream

        var first = pl.Segments.FirstOrDefault();
        var ext = pl.Map != null || (first != null && (first.Url.AbsolutePath.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase)
            || first.Url.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase)) || audioUri != null) ? ".mp4" : ".ts";
        var ws = DownloadWorkspace.ForStream(run, ext, ".m3u8");
        int n = Http.ConnectionsFor(cfg, rq, baseUri.Host);
        var keys = new SegmentTracks.KeyCache();
        if (!pl.Ended) { await RecordLiveAsync(run, ws, pl, baseUri, n, keys).ConfigureAwait(false); return; }

        var video = new SegmentTrack(Track.Video, ws.Part, baseUri.ToString(), pl.Map, pl.Segments);
        if (audioUri == null)
        {
            run.BeginDownloading(Track.Video);
            await SegmentTracks.TrackAsync(run, ws, video, n, keys, ct).ConfigureAwait(false);
            run.BeginFinishing();
            File.Move(ws.Part, ws.FinalPath);
            ws.DeleteTemp();
            return;
        }
        run.BeginDownloading(Track.Video, Track.Audio);
        var apart = ws.TrackFile(Track.Audio);
        await SegmentTracks.RunTracksAsync(ct,
            c => SegmentTracks.TrackAsync(run, ws, video, n, keys, c),
            async c =>
            {
                var apl = Parse(Text(await SegmentTracks.FetchAsync(rq, audioUri, null, null, c).ConfigureAwait(false)), audioUri);
                await SegmentTracks.TrackAsync(run, ws, new SegmentTrack(Track.Audio, apart, audioUri.ToString(), apl.Map, apl.Segments), n, keys, c).ConfigureAwait(false);
            }).ConfigureAwait(false);
        run.BeginFinishing();
        await ws.FinishTracksAsync(cfg, new List<string> { ws.Part, apart }, ct).ConfigureAwait(false);
        ws.DeleteTemp();
    }

    /// <summary>
    /// Records a live playlist: polls it for new segments and appends them until it ends or goes quiet. A live
    /// stream cannot be resumed, so stopping keeps what was recorded as the finished file, and a failure removes it.
    /// </summary>
    static async Task RecordLiveAsync(IJobRun run, DownloadWorkspace ws, HlsPlaylist pl, Uri baseUri, int n, SegmentTracks.KeyCache keys)
    {
        var rq = run.Request; var ct = run.Token;
        var part = ws.Part;
        run.BeginDownloading(Track.Video);
        run.Report(Track.Video, 0);
        run.MarkLive();
        long written = 0;
        bool finished = false;
        try
        {
            await using (var fs = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16, FileOptions.Asynchronous))
            {
                if (pl.Map != null)
                {
                    var init = await SegmentTracks.FetchAsync(rq, pl.Map.Url, pl.Map.Offset, pl.Map.Length, ct).ConfigureAwait(false);
                    await fs.WriteAsync(init, ct).ConfigureAwait(false);
                    written += init.Length;
                    run.Report(Track.Video, written);
                }
                long lastSeq = long.MinValue;
                int idle = 0;
                while (true)
                {
                    var fresh = pl.Segments.Where(s => s.Seq > lastSeq).ToList();
                    if (fresh.Count > 0)
                    {
                        idle = 0;
                        long baseWritten = written;
                        // counted segment by segment, so a stop in the middle of a batch still sees what is in the file
                        await SegmentTracks.BatchAsync(run, fresh, fs, n, keys, (b, _) => { written = baseWritten + b; run.Report(Track.Video, written); }, ct).ConfigureAwait(false);
                        lastSeq = fresh[^1].Seq;
                    }
                    if (pl.Ended) break;
                    // poll the playlist again after about half a segment duration
                    await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(pl.TargetDuration / 2, 1, 10)), ct).ConfigureAwait(false);
                    try
                    {
                        pl = Parse(Text(await SegmentTracks.FetchAsync(rq, baseUri, null, null, ct).ConfigureAwait(false)), baseUri);
                        if (pl.Segments.All(s => s.Seq <= lastSeq)) { if (++idle > 30) break; } else idle = 0; // nothing new for a long time: assume it ended
                    }
                    catch (Exception e) when (e is HttpRequestException or IOException)
                    {
                        if (++idle > 5) break; // playlist vanished: the broadcast ended
                    }
                }
                finished = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested && written > 0)
        {
            finished = true; // stopping a live recording keeps what was recorded
        }
        finally
        {
            if (!finished) try { File.Delete(part); } catch { }
        }
        run.BeginFinishing();
        File.Move(part, ws.FinalPath);
    }
}
