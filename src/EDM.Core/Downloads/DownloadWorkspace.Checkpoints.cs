using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace EDM.Downloads;

/// <summary>One byte range of <see cref="DownloadWorkspace.Part"/>: bytes from <see cref="Start"/> to <see cref="Pos"/> are on disk, the range ends at <see cref="End"/>.</summary>
sealed class PartRange
{
    public long Start { get; set; }
    public long Pos { get; set; }
    public long End { get; set; }
    /// <summary>Bytes of the range on disk; negative for a damaged range whose position is before its start.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public long Have => Math.Min(Pos, End) - Start;
}

/// <summary>Segment table of the single-file part (<see cref="DownloadWorkspace.Checkpoint"/>): which file it is and which byte ranges are done.</summary>
sealed class PartCheckpoint
{
    public string Url { get; set; } = "";
    public long Total { get; set; }
    public string? Validator { get; set; }
    public DateTimeOffset? LastModified { get; set; }
    public List<PartRange> Segments { get; set; } = new();

    /// <summary>Bytes the ranges hold.</summary>
    public long Done => Segments.Sum(x => Math.Max(0, x.Have));
}

/// <summary>
/// Resume record of a <see cref="SegmentTrack"/> file (<see cref="DownloadWorkspace.ResumableSegments"/>): which track
/// it is (source, segment count, first segment URL), how many segments the file holds in full, and how many bytes they
/// take. It exists only once the init segment is written, and <see cref="Bytes"/> never counts more than has been
/// flushed to disk.
/// </summary>
sealed record SegmentCheckpoint
{
    public string Source { get; set; } = "";
    public int Count { get; set; }
    public string First { get; set; } = "";
    public int Done { get; set; }
    public long Bytes { get; set; }

    public static SegmentCheckpoint For(SegmentTrack t) =>
        new() { Source = t.Source, Count = t.Segments.Count, First = t.Segments.FirstOrDefault()?.Url.ToString() ?? "" };

    public bool Matches(SegmentTrack t) =>
        Source == t.Source && Count == t.Segments.Count && First == (t.Segments.FirstOrDefault()?.Url.ToString() ?? "")
        && Done >= 0 && Done <= Count && Bytes >= 0;
}

/// <summary>
/// The checkpoints of the workspace's files: the segment table of the single-file part (<c>.part.fdl</c>) and the
/// segment count of each HLS/DASH file (<c>.seg</c>). Callers ask questions (bytes done, complete, resumable) instead
/// of parsing; an unreadable checkpoint answers as if there were none. Every save flushes the data file to disk
/// first (when asked), so a checkpoint never claims bytes the disk does not have, and then replaces the checkpoint
/// atomically and durably (<see cref="DurableFile.Write"/>). Saves are best effort: on failure the older checkpoint stays,
/// and it claims less.
/// </summary>
sealed partial class DownloadWorkspace
{
    // ------------------------------------------------------------- the single-file part

    PartCheckpoint? ReadPart()
    {
        try
        {
            if (!File.Exists(Part) || !File.Exists(Checkpoint)) return null;
            return JsonSerializer.Deserialize<PartCheckpoint>(File.ReadAllText(Checkpoint));
        }
        catch { return null; }
    }

    /// <summary>Bytes the part's checkpoint says are done; 0 without a part or checkpoint. The part file is preallocated, so its length says nothing.</summary>
    public long PartBytesDone() => ReadPart()?.Done ?? 0;

    /// <summary>Size of the file the part's checkpoint belongs to; -1 without a part or checkpoint.</summary>
    public long PartTotal() => ReadPart()?.Total ?? -1;

    /// <summary>
    /// The part's checkpoint when every byte is in (every range done, ranges covering the size, part file of that
    /// size), so the part only needs renaming; otherwise null.
    /// </summary>
    public PartCheckpoint? CompletePart()
    {
        var s = ReadPart();
        try
        {
            if (s == null || s.Total <= 0 || s.Segments.Count == 0) return null;
            if (s.Segments.Any(x => x.Pos < x.End) || !Covers(s)) return null;
            return new FileInfo(Part).Length == s.Total ? s : null;
        }
        catch { return null; }
    }

    /// <summary>The ranges of <paramref name="s"/>, put in order, cover 0 to <see cref="PartCheckpoint.Total"/> without a gap or an overlap.</summary>
    static bool Covers(PartCheckpoint s)
    {
        long at = 0;
        foreach (var r in s.Segments.OrderBy(x => x.Start).ThenBy(x => x.End))
        {
            if (r.Start != at || r.End < r.Start) return false;
            at = r.End;
        }
        return at == s.Total;
    }

    /// <summary>
    /// The part's checkpoint when the download can continue from it with what <paramref name="probe"/> found; otherwise null.
    /// A partial found only by file name (<paramref name="sameJob"/> false) must come from the same URL, since another job's
    /// file may share name and size. <paramref name="sourceChanged"/> is set when a usable checkpoint exists but the server's
    /// size or validator differs from it: the file was replaced. <paramref name="trustValidator"/> ignores a changed validator.
    /// A checkpoint whose ranges do not cover the file without a gap is not resumed.
    /// </summary>
    public PartCheckpoint? ResumablePart(ProbeResult probe, bool sameJob, bool trustValidator, out bool sourceChanged)
    {
        sourceChanged = false;
        if (!probe.Ranges) return null;
        var s = ReadPart();
        if (s == null || s.Segments.Count == 0) return null;
        if (!sameJob && s.Url != probe.FinalUri.ToString()) return null;
        if (s.Total != probe.Total) { sourceChanged = true; return null; }
        if (!trustValidator && s.Validator != null && probe.Validator != null && s.Validator != probe.Validator) { sourceChanged = true; return null; }
        if (!Covers(s)) return null; // a damaged table: resuming it would leave the bytes of a gap unfetched
        try { return new FileInfo(Part).Length == probe.Total ? s : null; }
        catch { return null; }
    }

    /// <summary>
    /// Up to <paramref name="count"/> pieces of at most <paramref name="bytes"/> bytes that the part's checkpoint marks
    /// as downloaded: from the middle of the first, middle and last done range. Empty without a checkpoint.
    /// </summary>
    public IReadOnlyList<(long At, int Len)> PartSamples(int count, int bytes)
    {
        var res = new List<(long, int)>();
        var done = ReadPart()?.Segments.Where(x => x.Have > 0).OrderBy(x => x.Start).ToList();
        if (done == null || done.Count == 0) return res;
        foreach (var i in new[] { 0, done.Count / 2, done.Count - 1 }.Distinct().Take(count))
        {
            var x = done[i];
            int len = (int)Math.Min(bytes, x.Have);
            res.Add((x.Start + (x.Have - len) / 2, len));
        }
        return res;
    }

    /// <summary>Saves the part's checkpoint, after flushing <paramref name="data"/> (the part's handle, if given) to disk; if that flush fails, the older checkpoint stays.</summary>
    public void SavePart(PartCheckpoint cp, SafeFileHandle? data)
    {
        try
        {
            if (data != null) RandomAccess.FlushToDisk(data);
            DurableFile.Write(Checkpoint, JsonSerializer.Serialize(cp));
        }
        catch { }
    }

    // ------------------------------------------------------------- HLS/DASH files

    /// <summary>The checkpoint of <paramref name="t"/>'s file when it describes that same track and the file holds its bytes; otherwise null.</summary>
    public SegmentCheckpoint? ResumableSegments(SegmentTrack t)
    {
        var path = SegmentCheckpoint(t.File);
        try
        {
            if (!File.Exists(path) || !File.Exists(t.File)) return null;
            var cp = JsonSerializer.Deserialize<SegmentCheckpoint>(File.ReadAllText(path));
            return cp != null && cp.Matches(t) && new FileInfo(t.File).Length >= cp.Bytes ? cp : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Saves the checkpoint of <paramref name="file"/>, first flushing <paramref name="data"/> (that file's handle) to disk
    /// when <paramref name="dataToDisk"/> is set; if that flush fails, the older checkpoint stays. The caller has already
    /// flushed its stream's buffer.
    /// </summary>
    public void SaveSegments(string file, SegmentCheckpoint cp, SafeFileHandle data, bool dataToDisk)
    {
        try
        {
            if (dataToDisk) RandomAccess.FlushToDisk(data);
            DurableFile.Write(SegmentCheckpoint(file), JsonSerializer.Serialize(cp));
        }
        catch { }
    }

    /// <summary>Removes the checkpoint of <paramref name="file"/>, which is about to start over.</summary>
    public void DropSegments(string file)
    {
        try { File.Delete(SegmentCheckpoint(file)); } catch { }
    }
}
