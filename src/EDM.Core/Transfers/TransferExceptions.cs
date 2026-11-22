using System.Net;

namespace EDM.Downloads;

sealed class RangeNotSupportedException : Exception { }
/// <summary>Server answered 200 / 416 to a conditional range request: the file on the server is not the one we started.</summary>
sealed class FileChangedException : Exception { }

/// <summary>Resuming would discard a large partial because the source no longer looks like the original.</summary>
sealed class SourceChangedException(SourceProblem kind, string msg) : Exception(msg)
{
    public SourceProblem Kind { get; } = kind;
}
sealed class ThrottledException(HttpStatusCode code, TimeSpan? retryAfter) : Exception($"server answered {(int)code}")
{
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
/// <summary>A worker gave up after repeated network errors. The segment goes back to the pool for another round.</summary>
sealed class RetryExhaustedException(string msg, Exception? inner = null) : Exception(msg, inner) { }
/// <summary>Errors that no amount of retrying fixes (disk full, access denied, ...).</summary>
sealed class FatalDownloadException(string msg, Exception? inner = null) : Exception(msg, inner) { }
/// <summary>The volume lacks room for what is still missing, found before the download starts.</summary>
sealed class InsufficientSpaceException(string msg) : Exception(msg) { }

/// <summary>A nested track download (see <see cref="Pair"/>) failed; carries its failure up to the job that runs it.</summary>
sealed class TrackFailedException(JobFailure failure) : Exception(failure.Message)
{
    public JobFailure Failure { get; } = failure;
}
