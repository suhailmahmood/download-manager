using System.Text.Json;

namespace EDM.Downloads;

sealed class JobRecord
{
    public string Id { get; set; } = "";
    public DownloadRequest Request { get; set; } = null!;
    public JobState State { get; set; }
    public string? FilePath { get; set; }
    public long Total { get; set; }
    public long Downloaded { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime? CompletedUtc { get; set; }
    public bool SizeUnverified { get; set; }
    /// <summary>Why the job is Failed, including whether the user must decide about its source; null for any other state.</summary>
    public JobFailure? Failure { get; set; }
}

/// <summary>
/// The files of a <see cref="DownloadManager"/>'s list in its data folder: jobs.json holds the unfinished jobs and is rewritten
/// on every save; history.jsonl holds the finished ones, one JSON record per line, appended as they finish (no cap, and no
/// rewrite of the whole history). Cookie and header values are encrypted (<see cref="Secret"/>) in both files.
/// </summary>
sealed class JobStore
{
    const string ListName = "jobs.json";
    readonly string _file;
    readonly string _history;
    /// <summary>Ids already written to <see cref="_history"/>. Guarded by <see cref="SaveLock"/>.</summary>
    readonly HashSet<string> _archived = new();
    /// <summary>FilePath of each job as last written to jobs.json, to notice a path that was learned after the last save.</summary>
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, string?> _savedPath = new();
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<DownloadRequest, SealCache> _sealed = new();

    /// <param name="readOnly">Read the list but never write it: another engine owns the data folder and keeps saving it.</param>
    public JobStore(string dataDir, bool readOnly)
    {
        _file = Path.Combine(dataDir, ListName);
        _history = Path.Combine(dataDir, "history.jsonl");
        SaveDisabled = readOnly;
    }

    /// <summary>One save at a time: the timer, Dispose and callers of <see cref="DownloadManager.Save"/> would otherwise interleave history appends and race on jobs.json.tmp.</summary>
    public object SaveLock { get; } = new();

    /// <summary>True when nothing may be written: the store is read-only, or <see cref="Load"/> found a list it must not overwrite (<see cref="ListLoadError"/>).</summary>
    public bool SaveDisabled { get; private set; }

    /// <summary>Set when jobs.json could not be read at start: the damaged file was moved here and the list started empty. Null otherwise.</summary>
    public string? CorruptListFile { get; private set; }

    /// <summary>
    /// Set when jobs.json exists but could not be read or set aside (locked by another program): the list started empty and
    /// nothing is saved this session, so the file on disk is never overwritten with the empty list. Null otherwise.
    /// </summary>
    public string? ListLoadError { get; private set; }

    /// <summary>Ids of the jobs in <paramref name="dataDir"/>'s jobs.json that were running or queued when it was last saved.</summary>
    public static HashSet<string> ActiveJobIds(string dataDir)
    {
        var ids = new HashSet<string>();
        try
        {
            var f = Path.Combine(dataDir, ListName);
            if (!File.Exists(f)) return ids;
            foreach (var r in JsonSerializer.Deserialize<List<JobRecord>>(File.ReadAllText(f)) ?? new())
                if (r.State.IsActive()) ids.Add(r.Id);
        }
        catch { }
        return ids;
    }

    /// <summary>The saved jobs, oldest first: the unfinished ones from jobs.json and the finished ones from history.jsonl. Records without a request are left out.</summary>
    public List<JobRecord> Load()
    {
        var recs = new List<JobRecord>();
        string? text = null;
        try
        {
            if (File.Exists(_file))
                for (int attempt = 0; ; attempt++)
                {
                    try { text = File.ReadAllText(_file); break; }
                    catch (IOException) when (attempt < 4) { Thread.Sleep(150); } // another program may hold the file for a moment
                }
        }
        catch (Exception e)
        {
            // present but unreadable (locked, no access): the list stays empty and is not saved, or the next save would replace the real list with it
            SaveDisabled = true;
            ListLoadError = $"The saved download list could not be read ({e.Message}). EDM started with an empty list and will not save changes this session, so the file is left as it is.";
        }
        if (text != null)
        {
            try { recs.AddRange(JsonSerializer.Deserialize<List<JobRecord>>(text) ?? new()); }
            catch (JsonException)
            {
                // damaged list: keep the file for recovery instead of overwriting it with the empty list at the next save
                try
                {
                    var bad = _file + ".corrupt";
                    File.Move(_file, bad, overwrite: true);
                    CorruptListFile = bad;
                }
                catch (Exception e)
                {
                    SaveDisabled = true;
                    ListLoadError = $"The saved download list is damaged and could not be set aside ({e.Message}). EDM started with an empty list and will not save changes this session, so the file is left as it is.";
                }
            }
        }
        try
        {
            if (File.Exists(_history))
            {
                // append-only: a later line for the same id replaces the earlier one, {"del":"id"} removes it
                var live = new Dictionary<string, JobRecord>();
                int lines = 0;
                foreach (var line in File.ReadLines(_history))
                {
                    if (line.Length == 0) continue;
                    lines++;
                    try
                    {
                        if (line.StartsWith("{\"del\"")) { if (JsonSerializer.Deserialize<Tombstone>(line) is { } t) live.Remove(t.Del); }
                        else if (JsonSerializer.Deserialize<JobRecord>(line) is { } r) live[r.Id] = r;
                    }
                    catch { /* skip a torn last line */ }
                }
                // a job that finished is appended here before jobs.json is rewritten without it: when a save was cut off in
                // between, both files hold it, and the finished record here is the newer one
                if (live.Count > 0) recs.RemoveAll(r => live.ContainsKey(r.Id));
                foreach (var r in live.Values) { recs.Add(r); _archived.Add(r.Id); }
                // once a fifth of the file is dead weight, write it out again without it (not while another engine appends to it)
                if (!SaveDisabled && lines >= 100 && lines - live.Count > lines / 5) RewriteHistory(live.Values);
            }
        }
        catch { }
        return recs.Where(r => r.Request != null).OrderBy(r => r.CreatedUtc).ToList();
    }

    /// <summary>Remembers <paramref name="j"/>'s file path as saved (a job just restored from the files).</summary>
    public void Loaded(DownloadJob j) => _savedPath[j.Id] = j.FilePath;

    /// <summary>True when the file path of <paramref name="j"/> is the one the last save wrote.</summary>
    public bool PathSaved(DownloadJob j) => _savedPath.TryGetValue(j.Id, out var saved) && saved == j.FilePath;

    /// <summary>The finished job <paramref name="id"/> changed (its file moved): the next save appends its record to the history again.</summary>
    public void Unarchive(string id) { lock (SaveLock) _archived.Remove(id); }

    /// <summary>Decrypts the cookie and header values that are still sealed. Plain values are left alone, so calling it again costs only a prefix check.</summary>
    public static void Unseal(DownloadRequest r)
    {
        if (Secret.IsSealed(r.Cookie)) r.Cookie = Secret.Open(r.Cookie);
        foreach (var (k, v) in r.Headers.ToArray())
            if (Secret.IsSealed(v)) r.Headers[k] = Secret.Open(v) ?? "";
    }

    sealed class Tombstone { [System.Text.Json.Serialization.JsonPropertyName("del")] public string Del { get; set; } = ""; }

    void RewriteHistory(IEnumerable<JobRecord> live) =>
        DurableFile.Write(_history, string.Concat(live.Select(r => JsonSerializer.Serialize(r) + "\n")));

    /// <summary>
    /// The encrypted cookie and header values of one request, so a save runs DPAPI only for a value that changed. Holds
    /// references to the request's own strings, never extra copies. Used only under <see cref="SaveLock"/>.
    /// </summary>
    sealed class SealCache
    {
        string? _plainCookie, _sealedCookie;
        Dictionary<string, (string Plain, string Sealed)> _headers = new(StringComparer.OrdinalIgnoreCase);

        public string? Cookie(string? plain)
        {
            if (plain != _plainCookie) _sealedCookie = Secret.Seal(plain);
            _plainCookie = plain;
            return _sealedCookie;
        }

        /// <summary>Encrypted header values; headers no longer on the request drop out of the cache.</summary>
        public Dictionary<string, string> Headers(Dictionary<string, string> plain)
        {
            var res = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var next = new Dictionary<string, (string Plain, string Sealed)>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in plain.ToArray())
            {
                var sealedV = _headers.TryGetValue(k, out var c) && c.Plain == v ? c.Sealed : Secret.Seal(v) ?? "";
                next[k] = (v, sealedV);
                res[k] = sealedV;
            }
            _headers = next;
            return res;
        }
    }

    /// <summary>A copy of the request with the cookie and header values encrypted, for the file only.</summary>
    DownloadRequest Sealed(DownloadRequest r)
    {
        var cache = _sealed.GetValue(r, _ => new SealCache());
        return new DownloadRequest
        {
            Url = r.Url, Referrer = r.Referrer, UserAgent = r.UserAgent, FileName = r.FileName, FileStem = r.FileStem, OutputDir = r.OutputDir,
            Connections = r.Connections, SpeedLimitKBps = r.SpeedLimitKBps, AudioUrl = r.AudioUrl, Quality = r.Quality, BatchId = r.BatchId, BatchName = r.BatchName,
            Cookie = cache.Cookie(r.Cookie), Headers = cache.Headers(r.Headers),
        };
    }

    JobRecord Record(DownloadJob j) => new()
    {
        Id = j.Id, Request = Sealed(j.Request), State = j.State, FilePath = j.FilePath, Total = j.Total,
        Downloaded = j.Downloaded, CreatedUtc = j.CreatedUtc, CompletedUtc = j.CompletedUtc, SizeUnverified = j.SizeUnverified,
        Failure = j.Failure,
    };

    /// <summary>
    /// Writes <paramref name="snap"/>, the whole list: unfinished jobs to jobs.json (rewritten); finished ones not yet in history.jsonl
    /// are appended to it, and so are delete markers for history entries no longer in the list. Call under <see cref="SaveLock"/>,
    /// and only while <see cref="SaveDisabled"/> is false. Throws when a file cannot be written.
    /// </summary>
    public void Save(List<DownloadJob> snap)
    {
        var done = snap.Where(j => j.State == JobState.Completed).ToList();
        var doneIds = done.Select(j => j.Id).ToHashSet();
        var gone = _archived.Where(id => !doneIds.Contains(id)).ToList();
        var fresh = done.Where(j => !_archived.Contains(j.Id)).ToList();
        if (gone.Count > 0 || fresh.Count > 0)
        {
            // removed or restarted entries get a short marker line, new ones a full record: nothing is rewritten
            var lines = gone.Select(id => JsonSerializer.Serialize(new Tombstone { Del = id }))
                .Concat(fresh.Select(j => JsonSerializer.Serialize(Record(j))));
            using (var h = new FileStream(_history, FileMode.OpenOrCreate, FileAccess.ReadWrite))
            {
                // a torn last line (power cut mid-append) gets its own line, so the first new record is not glued to it
                bool torn = h.Length > 0 && h.Seek(-1, SeekOrigin.End) >= 0 && h.ReadByte() != '\n';
                h.Seek(0, SeekOrigin.End);
                h.Write(System.Text.Encoding.UTF8.GetBytes((torn ? "\n" : "") + string.Concat(lines.Select(l => l + "\n"))));
                h.Flush(true); // on disk before jobs.json drops the finished jobs, so a power cut cannot lose them from both
            }
            foreach (var id in gone) _archived.Remove(id);
            foreach (var j in fresh) _archived.Add(j.Id);
        }
        var recs = snap.Where(j => j.State != JobState.Completed).Select(Record).ToList();
        DurableFile.Write(_file, JsonSerializer.Serialize(recs));
        var ids = snap.Select(j => j.Id).ToHashSet();
        foreach (var id in _savedPath.Keys) if (!ids.Contains(id)) _savedPath.TryRemove(id, out _); // removed jobs
        foreach (var j in snap) _savedPath[j.Id] = j.FilePath;
    }
}
