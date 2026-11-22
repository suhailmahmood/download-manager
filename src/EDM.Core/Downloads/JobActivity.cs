namespace EDM.Downloads;

/// <summary>
/// The one place that says which <see cref="JobState"/>s count as what. Every list filter, counter, bulk button,
/// tray command and notification rule asks here instead of spelling out its own set of states.
/// </summary>
public static class JobActivity
{
    /// <summary>
    /// The job is still working: queued, connecting, transferring or finishing up. Counters, the "Active" filter, the
    /// batch-finished rule, "when all done" and the restart-resume list use this. Finalizing counts because the job is
    /// not finished until it ends.
    /// </summary>
    public static bool IsActive(this JobState s) => s is JobState.Queued or JobState.Probing or JobState.Downloading or JobState.Finalizing;

    /// <summary>
    /// A pause request takes effect. Finalizing is excluded on purpose: it is a short merge/rename step that cannot be
    /// interrupted, so offering Pause there would do nothing. This is the only way <see cref="CanPause"/> differs from
    /// <see cref="IsActive"/>.
    /// </summary>
    public static bool CanPause(this JobState s) => s is JobState.Queued or JobState.Probing or JobState.Downloading;

    /// <summary>The job is stopped without having completed: paused by the user, or failed (resuming retries it).</summary>
    public static bool IsStopped(this JobState s) => s is JobState.Paused or JobState.Failed;

    /// <summary>Resume (or Retry) does something. Same states as <see cref="IsStopped"/>.</summary>
    public static bool CanResume(this JobState s) => s.IsStopped();

    /// <summary>The job has reached an end on its own: completed or failed. A paused job is not finished, it is waiting.</summary>
    public static bool IsFinished(this JobState s) => s is JobState.Completed or JobState.Failed;

    // ----------------------------------------------------------- batch scope

    /// <summary>True when no batch is picked (<paramref name="batchId"/> null: all downloads), or the job belongs to that batch.</summary>
    public static bool InBatch(this DownloadJob job, string? batchId) => batchId == null || job.Request.BatchId == batchId;

    /// <summary>The jobs the main list and the tray's bulk commands act on for the picked batch (null = all).</summary>
    public static IEnumerable<DownloadJob> InBatch(this IEnumerable<DownloadJob> jobs, string? batchId) => jobs.Where(j => j.InBatch(batchId));
}
