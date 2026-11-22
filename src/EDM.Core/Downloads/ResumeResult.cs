namespace EDM.Downloads;

/// <summary>Where a resume by hand (<see cref="DownloadManager.ResumeByHandAsync"/>) ended.</summary>
public enum ResumeStep
{
    /// <summary>Nothing done: the job cannot resume, a check for it is already under way, or it changed while the server was asked.</summary>
    Nothing,
    /// <summary>The job is queued (no problem, or the server still serves the same file).</summary>
    Resumed,
    /// <summary>The saved link returns a web page: the user must give a fresh link (relink).</summary>
    NeedsLink,
    /// <summary>The server serves a different file and no question was given: the user must agree before the partial is deleted.</summary>
    NeedsStartOver,
    /// <summary>The user agreed: the partial was deleted and the job starts from byte 0.</summary>
    StartedOver,
    /// <summary>The user declined: the job stays Failed with its partial.</summary>
    Kept,
    /// <summary>The server could not be asked (<see cref="ResumeResult.Error"/> says why). Nothing changed.</summary>
    CheckFailed,
}

/// <param name="Error">Why the check failed, for <see cref="ResumeStep.CheckFailed"/>.</param>
public sealed record ResumeResult(ResumeStep Step, string? Error = null);
