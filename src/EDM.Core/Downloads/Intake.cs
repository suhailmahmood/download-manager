namespace EDM.Downloads;

/// <summary>A batch that was started: kept by the GUI in batches.json so the list outlives the downloads in it.</summary>
public sealed class BatchEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public int Count { get; set; }
}

/// <summary>What the caller wants done with the links given to <see cref="Intake"/>.</summary>
public sealed class IntakeOptions
{
    /// <summary>Start the downloads right away; false adds them paused.</summary>
    public bool Start { get; set; } = true;
    /// <summary>The user asked for these downloads in EDM itself, so they start without the confirmation of <see cref="DownloadManager.ConfirmStarts"/>.</summary>
    public bool Confirmed { get; set; }
    /// <summary>True: every link is a video page. False: every link is a file. Null: pages are recognised by <see cref="PageInfo.LooksLikeVideoPage"/>.</summary>
    public bool? AsPage { get; set; }
    /// <summary>Target folder. Empty or equal to the configured download folder means "no explicit folder".</summary>
    public string? OutputDir { get; set; }
    /// <summary>File name; used only when a single link is added.</summary>
    public string? FileName { get; set; }
    /// <summary>File name without its extension, which EDM adds (<see cref="DownloadRequest.FileStem"/>); used only when a single link is added.</summary>
    public string? FileStem { get; set; }
    /// <summary>0 = the configured value for the host.</summary>
    public int Connections { get; set; }
    // video page choices
    /// <summary>An <see cref="AppConfig.VideoCodec"/> value; null = the configured one.</summary>
    public string? Codec { get; set; }
    public string? FormatId { get; set; }
    /// <summary>Without <see cref="FormatId"/>: the most quality to download (for example 720 for 720p), 0 for the best; null = <see cref="AppConfig.VideoQuality"/>.</summary>
    public int? MaxQuality { get; set; }
    public string? AudioTags { get; set; }
    /// <summary>Cookies (Netscape format) forwarded by the browser for pages that need a login.</summary>
    public string? Cookies { get; set; }
    /// <summary>Tag the added downloads as one batch, named <see cref="BatchName"/> or, when that is empty, by <see cref="Intake.DefaultBatchName"/>.</summary>
    public bool Batch { get; set; }
    public string? BatchName { get; set; }

    /// <summary>A separate set of options with the same values.</summary>
    public IntakeOptions Copy() => (IntakeOptions)MemberwiseClone();
}

/// <summary>A link that became a download. <see cref="Page"/> is the extraction result when the link was a video page.</summary>
public sealed record IntakeAdded(string Link, DownloadJob Job, FormatChooser.Result? Page);

/// <summary>A link that did not become a download. <see cref="Error"/> is the exception behind <see cref="Reason"/>.</summary>
public sealed record IntakeFailure(string Link, string Reason, Exception Error);

public sealed class IntakeResult
{
    public List<IntakeAdded> Added { get; } = new();
    public List<IntakeFailure> Failures { get; } = new();
    /// <summary>Set when the downloads were tagged as a batch and at least one was added.</summary>
    public string? BatchId { get; set; }
}

/// <summary>
/// Turns what the user gave (links, or a video page) into downloads: validates the links, decides page or file, extracts pages
/// (<see cref="PageInfo"/>), applies folder, file name and batch tag, and adds the jobs to the <see cref="DownloadManager"/>.
/// The GUI windows, the control protocol (<see cref="IpcServer"/>) and the CLI all go through it.
/// When several links are added together the manager is told they are a group (see <see cref="DownloadManager.JobAdded"/>).
/// </summary>
public sealed class Intake
{
    readonly DownloadManager _mgr;
    readonly Action<BatchEntry>? _onBatch;

    /// <param name="pages">Reads video pages; default: yt-dlp with the manager's config.</param>
    /// <param name="onBatch">Called once with the batch record after a batch was added (the GUI keeps its batch list there). May run on a pool thread.</param>
    public Intake(DownloadManager manager, PageInfo? pages = null, Action<BatchEntry>? onBatch = null)
    {
        _mgr = manager; Pages = pages ?? new PageInfo(manager.Config); _onBatch = onBatch;
    }

    /// <summary>The page reader behind this intake; <see cref="IpcServer"/> asks it for the quality menu, so a click reuses that extraction.</summary>
    public PageInfo Pages { get; }

    public static bool IsHttp(string? link) => Uri.TryCreate(link, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// <summary>The folder to store in the request: null when it is empty or the default folder, so the job follows later changes of the default.</summary>
    static string? ExplicitDir(string? dir, AppConfig cfg)
    {
        dir = dir?.Trim();
        return string.IsNullOrEmpty(dir) || string.Equals(dir, cfg.DownloadDir, StringComparison.OrdinalIgnoreCase) ? null : dir;
    }

    /// <summary>
    /// A link, ready to download, and the extraction behind it when it was a page. Throws when the link is not usable;
    /// a page that takes longer than <see cref="PageInfo.AttemptTimeout"/> throws <see cref="TimeoutException"/>.
    /// </summary>
    public static async Task<(DownloadRequest Request, FormatChooser.Result? Page)> PrepareAsync(
        string link, IntakeOptions o, AppConfig cfg, PageInfo? pages = null, CancellationToken ct = default)
    {
        if (!IsHttp(link)) throw new ArgumentException("Not a valid http(s) URL: " + link);
        DownloadRequest rq; FormatChooser.Result? page = null;
        if (o.AsPage ?? PageInfo.LooksLikeVideoPage(link))
        {
            page = await (pages ?? new PageInfo(cfg)).ChooseAsync(new PageQuery(link, o.Cookies, o.Codec ?? cfg.VideoCodec, o.AudioTags), o.FormatId, o.Connections, ct, o.MaxQuality ?? cfg.VideoQuality).ConfigureAwait(false);
            rq = page.Request;
        }
        else rq = new DownloadRequest { Url = link, Connections = o.Connections };
        if (!string.IsNullOrWhiteSpace(o.FileName)) rq.FileName = o.FileName.Trim();
        // a page's extension is known now, from the format it downloads; a file's or a stream's once its download starts
        if (Naming.Stem(o.FileStem) is { } stem)
        {
            if (page != null) rq.FileName = stem + Path.GetExtension(rq.FileName);
            else rq.FileStem = stem;
        }
        rq.OutputDir = ExplicitDir(o.OutputDir, cfg);
        return (rq, page);
    }

    /// <summary>
    /// Adds each link as a download. A link that cannot be added is reported in <see cref="IntakeResult.Failures"/> and the others still go in.
    /// Throws <see cref="OperationCanceledException"/> when <paramref name="ct"/> is canceled; links added before that stay added.
    /// </summary>
    /// <param name="progress">Called with (position, total) before each link; after a page extraction it runs on a pool thread.</param>
    public async Task<IntakeResult> AddAsync(IEnumerable<string> links, IntakeOptions o, CancellationToken ct = default, Action<int, int>? progress = null)
    {
        var list = links.Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList();
        var res = new IntakeResult();
        var group = list.Count > 1;
        var one = o;
        if (group)
        {
            // a file name is for a single link; the batch tag is applied below
            one = o.Copy();
            one.FileName = null; one.FileStem = null; one.Batch = false; one.BatchName = null;
        }
        string? batchId = null, batchName = null; DateTime? created = null;
        if (o.Batch && list.Count > 0)
        {
            batchId = Guid.NewGuid().ToString("N")[..8];
            batchName = string.IsNullOrWhiteSpace(o.BatchName) ? DefaultBatchName(list, BatchNamesInList()) : o.BatchName.Trim();
            created = DateTime.UtcNow; // one timestamp for the whole batch
        }
        try
        {
            for (int i = 0; i < list.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(i + 1, list.Count);
                try
                {
                    var (rq, page) = await PrepareAsync(list[i], one, _mgr.Config, Pages, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested(); // the caller gave up while extracting: add nothing more
                    rq.BatchId = batchId; rq.BatchName = batchName;
                    res.Added.Add(new IntakeAdded(list[i], _mgr.Add(rq, o.Start, created, group, o.Confirmed), page));
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (Exception e) { res.Failures.Add(new IntakeFailure(list[i], e.Message, e)); }
            }
        }
        finally
        {
            // also when canceled: the downloads already added carry the batch id, so the batch is recorded with them
            if (batchId != null && res.Added.Count > 0)
            {
                res.BatchId = batchId;
                _onBatch?.Invoke(new BatchEntry { Id = batchId, Name = batchName!, CreatedUtc = created!.Value, Count = res.Added.Count });
            }
        }
        return res;
    }

    /// <summary>
    /// The name a batch gets when none is given: the site when every usable link is on one site, otherwise "Batch N", N one more
    /// than the highest "Batch N" among <paramref name="existingNames"/> (1 when there is none).
    /// </summary>
    public static string DefaultBatchName(IReadOnlyCollection<string> links, IEnumerable<string> existingNames)
    {
        var sites = links.Where(IsHttp).Select(l => RootDomain(new Uri(l).Host)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (sites.Count == 1) return sites[0];
        int max = 0;
        foreach (var n in existingNames)
            if (n.StartsWith("Batch ", StringComparison.OrdinalIgnoreCase) && int.TryParse(n.AsSpan(6), out var k)) max = Math.Max(max, k);
        return "Batch " + (max + 1);
    }

    /// <summary>Batch names on the downloads in the list.</summary>
    IEnumerable<string> BatchNamesInList() => _mgr.Jobs.Select(j => j.Request.BatchName).OfType<string>();

    /// <summary>Host without its subdomains (cdn.mp3quran.net → mp3quran.net); keeps three labels for second-level country suffixes (bbc.co.uk).</summary>
    static string RootDomain(string host)
    {
        var p = host.Split('.');
        if (p.Length <= 2 || System.Net.IPAddress.TryParse(host, out _)) return host;
        var sld = p[^1].Length == 2 && p[^2] is "co" or "com" or "org" or "net" or "gov" or "edu" or "ac";
        return string.Join('.', p[^(sld ? 3 : 2)..]);
    }
}
