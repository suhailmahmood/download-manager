namespace EDM.Presentation;

/// <summary>Which states the download list shows.</summary>
public enum ListFilter { All, Active, Done, Stopped }

/// <summary>A job as the list holds it: the job, the name it shows (a view caches it) and the order the list first saw it in.</summary>
public interface IListRow
{
    DownloadJob Job { get; }
    string Name { get; }
    /// <summary>Breaks ties in the date orders, so downloads added together keep their add order.</summary>
    int Seq { get; }
}

/// <summary>The filter button counts for the picked batch, and the total speed of everything downloading.</summary>
public sealed record ListCounts(int All, int Active, int Done, int Stopped, double Speed);

/// <summary>One entry of the batch picker: null id for all downloads.</summary>
public sealed record BatchChoice(string? Id, string Label);

/// <summary>
/// The rules of the main download list, without any UI: which rows show for the state filter, the picked batch and the
/// search text, their order, the counts, the batch picker labels, the status line, the empty-list text and which jobs the
/// bulk commands act on. The main window and the tray render what this returns.
/// </summary>
public sealed class DownloadList
{
    /// <summary>Sort keys (as saved in the UI settings) and their labels.</summary>
    public static readonly (string Key, string Label)[] SortChoices =
    {
        ("newest", "Newest first"), ("oldest", "Oldest first"), ("name", "Name A–Z"), ("size", "Largest first"),
    };

    public ListFilter Filter { get; set; }
    /// <summary>The picked batch, or null for all downloads. The tray's bulk commands follow it too.</summary>
    public string? BatchId { get; set; }
    string _query = "";
    /// <summary>Search text, trimmed; matches the name or the URL, ignoring case.</summary>
    public string Query { get => _query; set => _query = (value ?? "").Trim(); }
    /// <summary>One of the <see cref="SortChoices"/> keys; anything else sorts newest first.</summary>
    public string Sort { get; set; } = "newest";

    // ------------------------------------------------------------ rows

    /// <summary>The row shows: its state passes the filter, it is in the picked batch, and the search text (if any) is in its name or URL.</summary>
    public bool Matches(IListRow r)
    {
        var s = r.Job.State;
        bool ok = Filter switch
        {
            ListFilter.Active => s.IsActive(),
            ListFilter.Done => s == JobState.Completed,
            ListFilter.Stopped => s.IsStopped(),
            _ => true,
        };
        if (!ok || !r.Job.InBatch(BatchId)) return false;
        var q = _query;
        return q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || r.Job.Url.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The list order. Newest / oldest go by when a download was added, except under the Completed filter where it is when it
    /// finished; ties keep the add order. Typed, so a view that re-sorts does not read the keys through reflection.
    /// </summary>
    public RowOrder Order => new(Sort, Filter == ListFilter.Done);

    public sealed class RowOrder(string sort, bool byCompleted) : IComparer<IListRow>, System.Collections.IComparer
    {
        DateTime Date(IListRow r) => byCompleted ? r.Job.CompletedUtc ?? DateTime.MinValue : r.Job.CreatedUtc;

        public int Compare(IListRow? a, IListRow? b)
        {
            switch (sort)
            {
                case "name": return string.Compare(a!.Name, b!.Name, StringComparison.CurrentCulture);
                case "size": return b!.Job.Total.CompareTo(a!.Job.Total);
            }
            int c = sort == "oldest" ? Date(a!).CompareTo(Date(b!)) : Date(b!).CompareTo(Date(a!));
            return c != 0 ? c : a!.Seq.CompareTo(b!.Seq);
        }

        int System.Collections.IComparer.Compare(object? x, object? y) => Compare((IListRow?)x, (IListRow?)y);
    }

    // ------------------------------------------------------------ filter buttons

    /// <summary>
    /// The filter after a filter button is clicked. With the batch picker in place of the "All" button, clicking the lit button
    /// again goes back to every state.
    /// </summary>
    public ListFilter Pick(ListFilter clicked, bool batchPickerShown) =>
        clicked == Filter && batchPickerShown ? ListFilter.All : clicked;

    /// <summary>Counts per filter button, for the picked batch only; the speed is over every download.</summary>
    public ListCounts Count(IEnumerable<DownloadJob> jobs)
    {
        double speed = 0; int all = 0, active = 0, done = 0, stopped = 0;
        foreach (var j in jobs)
        {
            var s = j.State;
            if (s == JobState.Downloading) speed += j.Speed;
            if (!j.InBatch(BatchId)) continue;
            all++;
            if (s.IsActive()) active++;
            else if (s == JobState.Completed) done++;
            else stopped++;
        }
        return new ListCounts(all, active, done, stopped, speed);
    }

    /// <summary>The line at the bottom of the window: active downloads and their speed (or Idle), the speed limit, connections per download.</summary>
    public static string Status(ListCounts c, AppConfig cfg)
    {
        var lim = cfg.SpeedLimitKBps;
        return (c.Active > 0 ? $"{c.Active} active  ·  {JobText.Speed(c.Speed)}" : "Idle") +
            (lim > 0 ? $"  ·  limit {lim} KB/s" : "") + $"  ·  {cfg.Connections} connections per download";
    }

    /// <summary>What an empty list says: nothing matches the filter, or there are no downloads at all.</summary>
    public static (string Title, string Hint) EmptyText(bool anyJobs) => anyJobs
        ? ("Nothing here", "No downloads match this filter.")
        : ("No downloads yet", "Press Add URL, drop a link here, or send one from the browser extension.");

    // ------------------------------------------------------------ batches

    /// <summary>The batch picker is shown (in place of the "All" button) while any batch is on record.</summary>
    public static bool ShowsBatchPicker(IReadOnlyList<BatchEntry> history) => history.Count > 0;

    /// <summary>
    /// The batch picker entries: all downloads first, then every batch on record, newest first, with how many of its downloads
    /// are done (or "cleared" when none is left in the list). A picked batch that is no longer on record is dropped first.
    /// </summary>
    public IReadOnlyList<BatchChoice> Batches(IReadOnlyCollection<DownloadJob> jobs, IReadOnlyList<BatchEntry> history)
    {
        if (BatchId != null && history.All(b => b.Id != BatchId)) BatchId = null;
        var live = jobs.Where(j => j.Request.BatchId != null).GroupBy(j => j.Request.BatchId!)
            .ToDictionary(g => g.Key, g => g.Count(j => j.State == JobState.Completed));
        var list = new List<BatchChoice> { new(null, $"All downloads · {jobs.Count}") };
        for (int i = history.Count - 1; i >= 0; i--)
        {
            var b = history[i];
            list.Add(new(b.Id, live.TryGetValue(b.Id, out var done) ? $"{b.Name} ({done}/{b.Count} done)" : $"{b.Name} (cleared)"));
        }
        return list;
    }

    /// <summary>" (batch name)" while a batch is picked, else "": the tray appends it to "Pause all" and "Resume all".</summary>
    public string BatchSuffix(IReadOnlyList<BatchEntry> history) =>
        BatchId == null ? "" : $" ({history.FirstOrDefault(b => b.Id == BatchId)?.Name ?? "batch"})";

    // ------------------------------------------------------------ bulk command scope

    /// <summary>What the window's bulk buttons act on: exactly the rows that show (filter, batch and search).</summary>
    public List<DownloadJob> Shown<T>(IEnumerable<T> rows) where T : IListRow => rows.Where(r => Matches(r)).Select(r => r.Job).ToList();

    /// <summary>What the tray's "Pause all" / "Resume all" act on: every download in the picked batch, whatever the filter and search.</summary>
    public List<DownloadJob> BatchScope(IEnumerable<DownloadJob> jobs) => jobs.InBatch(BatchId).ToList();
}
