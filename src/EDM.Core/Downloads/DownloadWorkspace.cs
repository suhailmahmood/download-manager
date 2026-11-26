namespace EDM.Downloads;

/// <summary>Which track of a video+audio download a file belongs to.</summary>
enum Track { Video, Audio }

/// <summary>
/// Owns every file one download job creates next to its final file: the single-file part and its
/// checkpoint, the video and audio track files (each with the work folder of the nested job that
/// fetches it), the segment checkpoints of HLS/DASH files and the mux output. Strategies ask for files by role instead of building suffixes,
/// the final path is unique against all of these, and <see cref="DeleteTemp"/> / <see cref="DeleteAll"/>
/// remove them in one place. It also owns the checkpoints of those files (DownloadWorkspace.Checkpoints.cs).
/// A workspace is identified by its final path, which the job persists, so <see cref="Open"/> on that path finds
/// the job's own leftovers again.
/// </summary>
sealed partial class DownloadWorkspace
{
    DownloadWorkspace(string finalPath) { FinalPath = finalPath; }

    public string FinalPath { get; }

    /// <summary>The single file being downloaded (segmented HTTP, or the one stream of HLS/DASH).</summary>
    public string Part => FinalPath + ".part";
    /// <summary>Segment table of <see cref="Part"/>, saved so the download can resume.</summary>
    public string Checkpoint => Part + ".fdl";
    /// <summary>Where <see cref="Checkpoint"/> is written before it replaces the old one.</summary>
    public string CheckpointTemp => Checkpoint + ".tmp";
    public string TrackFile(Track t) => FinalPath + (t == Track.Video ? ".v.part" : ".a.part");
    /// <summary>Which segments an HLS/DASH file (<see cref="Part"/> or a <see cref="TrackFile"/>) holds, saved so the download can resume.</summary>
    public string SegmentCheckpoint(string file) => file + ".seg";
    /// <summary>Folder where the nested job that fetches a track runs.</summary>
    public string TrackWork(Track t) => TrackFile(t) + ".dl";
    /// <summary>The workspace of the nested job that fetches a track: its part and checkpoint live in <see cref="TrackWork"/>.</summary>
    public DownloadWorkspace TrackJob(Track t) => Open(Path.Combine(TrackWork(t), "track.bin"));
    /// <summary>Where ffmpeg writes before the result is renamed to <see cref="FinalPath"/>.</summary>
    public string MuxOutput => Path.Combine(Path.GetDirectoryName(FinalPath)!,
        Path.GetFileNameWithoutExtension(FinalPath) + ".edm-mux" + Path.GetExtension(FinalPath));

    IEnumerable<string> TempPaths() => new[]
    {
        Part, Checkpoint, CheckpointTemp, TrackFile(Track.Video), TrackFile(Track.Audio),
        TrackWork(Track.Video), TrackWork(Track.Audio), MuxOutput,
    }.Concat(new[] { Part, TrackFile(Track.Video), TrackFile(Track.Audio) }
        .SelectMany(f => new[] { SegmentCheckpoint(f), SegmentCheckpoint(f) + ".tmp" }));

    // ------------------------------------------------------------- choosing the path

    /// <summary>The workspace of a known final path (resume, or looking for a partial by file name). Touches nothing on disk.</summary>
    public static DownloadWorkspace Open(string finalPath) => new(finalPath);

    /// <summary>
    /// Final paths handed out by <see cref="Create"/> in this process and not yet given up, so two jobs that start at once never get
    /// the same path before either has a file on disk. Given up when the file is committed, the temp files are deleted, or the run ends
    /// (<see cref="Release"/>); a path that has files on disk stays taken through <see cref="InUse"/>. Guarded by itself.
    /// </summary>
    static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// A new workspace in <paramref name="dir"/> (created if missing) whose final path and temp files collide with nothing on disk
    /// and with no path another <see cref="Create"/> has reserved. Its final path stays reserved until <see cref="Release"/>.
    /// </summary>
    public static DownloadWorkspace Create(string dir, string name)
    {
        Directory.CreateDirectory(dir);
        var stem = Path.GetFileNameWithoutExtension(name);
        var ext = Path.GetExtension(name);
        lock (Reserved)
        {
            var ws = new DownloadWorkspace(Path.Combine(dir, name));
            for (int i = 1; Reserved.Contains(Key(ws.FinalPath)) || ws.InUse(); i++)
                ws = new DownloadWorkspace(Path.Combine(dir, $"{stem} ({i}){ext}"));
            Reserved.Add(Key(ws.FinalPath));
            return ws;
        }
    }

    /// <summary>Gives up the reservation <see cref="Create"/> made for <paramref name="finalPath"/>; nothing happens when there is none.</summary>
    internal static void Release(string finalPath)
    {
        lock (Reserved) Reserved.Remove(Key(finalPath));
    }

    /// <summary>Whether <see cref="Create"/> has reserved <paramref name="finalPath"/> for a job that is still running, so any partial there is that job's.</summary>
    internal static bool IsReserved(string finalPath)
    {
        lock (Reserved) return Reserved.Contains(Key(finalPath));
    }

    static string Key(string path) => Path.GetFullPath(path);

    bool InUse() => Exists(FinalPath) || TempPaths().Any(Exists);
    static bool Exists(string p) => File.Exists(p) || Directory.Exists(p);

    /// <summary>
    /// Workspace for an HLS, DASH or video+audio run, handed to the run. A job that already has a final
    /// path that is not yet a finished file keeps it (its own leftovers are found again); otherwise a new name is chosen.
    /// A stream's size is not known yet.
    /// </summary>
    internal static DownloadWorkspace ForStream(IJobRun run, string ext, params string[] dropExt)
    {
        var ws = run.FilePath != null && !File.Exists(run.FilePath)
            ? Open(run.FilePath)
            : Create(run.Request.OutputDir ?? run.Config.DownloadDir, StreamName(run.Request, ext, dropExt));
        run.Adopt(ws);
        run.SetTotal(Track.Video, -1);
        return ws;
    }

    /// <summary>File name for a stream: the requested name, else the requested stem with <paramref name="ext"/>, else the playlist's name, else a time stamp; <paramref name="ext"/> replaces a missing or <paramref name="dropExt"/> extension.</summary>
    internal static string StreamName(DownloadRequest rq, string ext, params string[] dropExt)
    {
        string name;
        if (!string.IsNullOrWhiteSpace(rq.FileName)) name = Naming.Sanitize(rq.FileName);
        else if (!string.IsNullOrWhiteSpace(rq.FileStem)) return Naming.Sanitize(rq.FileStem + ext);
        else
        {
            var stem = Path.GetFileNameWithoutExtension(Naming.LastSegment(new Uri(rq.Url)));
            name = Naming.Sanitize(string.IsNullOrEmpty(stem) || stem is "index" or "master" or "manifest" ? $"video-{DateTime.Now:yyyyMMdd-HHmmss}" : stem);
        }
        if (!Path.HasExtension(name) || dropExt.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase))
            name = Path.GetFileNameWithoutExtension(name) + ext;
        return name;
    }

    // ------------------------------------------------------------- finishing

    /// <summary>Single-file download complete: the part becomes the final file and the checkpoint goes away.</summary>
    public void CommitPart()
    {
        File.Move(Part, FinalPath);
        Release(FinalPath);
        try { File.Delete(Checkpoint); } catch { }
    }

    /// <summary>Merges <paramref name="parts"/> into the final file with ffmpeg, or renames a single one, then removes the parts.</summary>
    public async Task FinishTracksAsync(AppConfig cfg, IReadOnlyList<string> parts, CancellationToken ct)
    {
        if (parts.Count == 1) { File.Move(parts[0], FinalPath); Release(FinalPath); return; }
        var tmp = MuxOutput;
        try { await Mux.RunAsync(cfg, parts.ToArray(), tmp, ct).ConfigureAwait(false); }
        catch (FileNotFoundException)
        {
            throw new FileNotFoundException($"ffmpeg not found; downloaded tracks kept as {string.Join(" and ", parts)}. Run: edm config ffmpeg <path-to-ffmpeg.exe>");
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
        File.Move(tmp, FinalPath);
        Release(FinalPath);
        foreach (var p in parts) try { File.Delete(p); } catch { }
    }

    // ------------------------------------------------------------- deleting

    /// <summary>Removes everything but the final file: parts, checkpoints, tracks, work folders, mux output. Gives up the path's reservation.</summary>
    public void DeleteTemp()
    {
        foreach (var p in TempPaths())
        {
            try { File.Delete(p); } catch { }
            try { if (Directory.Exists(p)) Directory.Delete(p, true); } catch { }
        }
        Release(FinalPath);
    }

    /// <summary>Removes the temp files and the final file.</summary>
    public void DeleteAll()
    {
        DeleteTemp();
        try { File.Delete(FinalPath); } catch { }
    }
}
