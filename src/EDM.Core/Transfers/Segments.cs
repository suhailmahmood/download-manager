namespace EDM.Transfers;

/// <summary>
/// A byte window [Start, End) of the target file. <see cref="End"/> can be shrunk by the scheduler while a
/// worker is reading it: the worker stops where its neighbour begins
/// (a connection's range end is "next segment start - 1").
/// Pos and End change only through <see cref="SegmentTable"/>, which keeps its byte count in step.
/// </summary>
sealed class Segment
{
    long _end, _pos;
    public long Start { get; }
    public bool Active; // guarded by SegmentTable.gate

    public Segment(long start, long end, long pos) { Start = start; _end = end; _pos = pos; }

    public long End => Volatile.Read(ref _end);
    public long Pos => Volatile.Read(ref _pos);
    public long Remaining => Math.Max(0, End - Pos);
    public bool Done => Pos >= End;
    /// <summary>Bytes of this segment that are in the file.</summary>
    public long Counted => Math.Max(0, Math.Min(Pos, End) - Start);

    /// <summary>Called by <see cref="SegmentTable"/> only, under its gate.</summary>
    internal void Set(long pos, long end) { Volatile.Write(ref _pos, pos); Volatile.Write(ref _end, end); }
}

sealed class SegmentTable
{
    readonly object _gate = new();
    readonly List<Segment> _segs = new();
    readonly long _minSplit;
    readonly bool _canSplit;
    long _downloaded; // sum of Counted over all segments; written under _gate

    public SegmentTable(long minSplit, bool canSplit) { _minSplit = minSplit; _canSplit = canSplit; }

    public IReadOnlyList<Segment> Segments { get { lock (_gate) return _segs.ToArray(); } }

    public void Add(long start, long end, long pos)
    {
        lock (_gate) { var s = new Segment(start, end, pos); _segs.Add(s); Volatile.Write(ref _downloaded, _downloaded + s.Counted); }
    }

    public static SegmentTable Even(long total, int parts, long minSplit)
    {
        var t = new SegmentTable(minSplit, canSplit: true);
        parts = (int)Math.Clamp(Math.Min(parts, total / Math.Max(1, minSplit)), 1, 1024);
        long size = (total + parts - 1) / parts;
        size = (size + 4095) & ~4095L;
        for (long s = 0; s < total; s += size) t.Add(s, Math.Min(total, s + size), s);
        return t;
    }

    /// <summary>Moves a segment's position and end, keeping <see cref="Downloaded"/> exact. Caller holds _gate.</summary>
    void Move(Segment s, long pos, long end)
    {
        long before = s.Counted;
        s.Set(pos, end);
        Volatile.Write(ref _downloaded, _downloaded + s.Counted - before);
    }

    /// <summary>The worker owning <paramref name="s"/> has the file filled up to <paramref name="pos"/> (or restarts there).</summary>
    public void SetPos(Segment s, long pos) { lock (_gate) Move(s, pos, s.End); }

    /// <summary>The worker owning <paramref name="s"/> learnt where it really ends.</summary>
    public void SetEnd(Segment s, long end) { lock (_gate) Move(s, s.Pos, end); }

    public void Pin(Segment s) { lock (_gate) s.Active = true; }

    /// <summary>
    /// 1) an unclaimed segment; else 2) split the active segment with the most bytes left in half and
    /// take the upper half (dynamic re-segmentation). Returns null when nothing is worth taking.
    /// </summary>
    public Segment? Acquire()
    {
        lock (_gate)
        {
            foreach (var s in _segs)
                if (!s.Active && !s.Done) { s.Active = true; return s; }

            if (!_canSplit) return null;
            Segment? victim = null; long best = 0;
            foreach (var s in _segs)
                if (s.Active && s.Remaining > best) { best = s.Remaining; victim = s; }
            if (victim == null || best < 2 * _minSplit) return null;

            long mid = victim.Pos + best / 2;
            mid = (mid + 4095) & ~4095L;
            long oldEnd = victim.End;
            if (mid >= oldEnd) return null;
            Move(victim, victim.Pos, mid); // victim now stops at mid
            var ns = new Segment(mid, oldEnd, mid) { Active = true };
            _segs.Add(ns);
            return ns;
        }
    }

    public void Release(Segment s) { lock (_gate) s.Active = false; }

    /// <summary>Bytes in the file: the sum of every segment's <see cref="Segment.Counted"/>, kept up to date as segments move.</summary>
    public long Downloaded => Volatile.Read(ref _downloaded);

    public bool AllDone
    {
        get
        {
            lock (_gate)
            {
                foreach (var s in _segs) if (!s.Done) return false;
                return true;
            }
        }
    }

    /// <summary>The segments at one instant (no split halfway through), as the segment bar draws them and the checkpoint saves them.</summary>
    public SegmentInfo[] Snapshot()
    {
        lock (_gate)
        {
            var a = new SegmentInfo[_segs.Count];
            for (int i = 0; i < a.Length; i++) { var s = _segs[i]; a[i] = new SegmentInfo(s.Start, Math.Min(s.Pos, s.End), s.End, s.Active && !s.Done); }
            return a;
        }
    }
}
