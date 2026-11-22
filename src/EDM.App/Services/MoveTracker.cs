namespace EDM.App.Services;

/// <summary>
/// Follows files dragged out of EDM after the drop. Explorer may still be moving them (a move to another drive copies first and
/// deletes last), so this looks for a while, whether or not the window the drag started from is still open. Each file found
/// elsewhere becomes its download's file path.
/// </summary>
public static class MoveTracker
{
    /// <summary>
    /// Watches the files in <paramref name="before"/> until each has turned up elsewhere or the patience runs out.
    /// <paramref name="drop"/> is the top-level window under the drop point; <paramref name="moveReported"/> says whether the drag
    /// reported a move. <paramref name="moved"/> is called, on the caller's thread, with each download and its file's new path.
    /// </summary>
    /// <returns>The downloads whose files left without turning up (Recycle Bin, a place EDM cannot see).</returns>
    public static async Task<HashSet<DownloadJob>> FollowAsync(DownloadManager mgr, IReadOnlyDictionary<DownloadJob, MovedFile> before, nint drop,
        bool moveReported, Action<DownloadJob, string>? moved = null)
    {
        var pending = new Dictionary<DownloadJob, MovedFile>(before);
        // a reported move may still be copying; without one, a file still in place after a second was not moved
        int patience = moveReported ? 600 : 10;
        for (int tick = 0; tick < patience && pending.Count > 0; tick++)
        {
            if (tick > 0) await Task.Delay(tick < 10 ? 100 : 500);
            foreach (var (job, mf) in pending.ToList())
            {
                // the disk is looked at off the UI thread: a network drive can stall
                var path = job.FilePath;
                var now = await Task.Run(() => File.Exists(path) ? null : mf.After(drop));
                if (now == null) continue;
                pending.Remove(job);
                mgr.FileMoved(job, now);
                moved?.Invoke(job, now);
            }
        }
        var left = pending.Keys.Select(j => (Job: j, Path: j.FilePath)).ToList();
        return await Task.Run(() => left.Where(x => !File.Exists(x.Path)).Select(x => x.Job).ToHashSet());
    }
}
