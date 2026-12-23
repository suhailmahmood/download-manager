using System.Net;
using System.Text.Json.Serialization;

namespace EDM.Downloads;

/// <summary>What kind of failure ended a run. See <see cref="JobFailure"/>.</summary>
public enum FailureKind
{
    /// <summary>Anything not covered below (bad manifest, ffmpeg missing, ...).</summary>
    Other,
    /// <summary>The server answered with an error status; <see cref="JobFailure.HttpStatus"/> says which.</summary>
    Http,
    /// <summary>The source no longer matches a guarded partial; <see cref="JobFailure.Problem"/> says how.</summary>
    SourceChanged,
    /// <summary>Connections kept failing (network errors, throttling) until the workers gave up.</summary>
    RetriesExhausted,
    /// <summary>The local file could not be created, opened or written (disk full, access denied), or the volume lacks the room the download needs.</summary>
    Disk,
    /// <summary>An error no retry fixes that did not come from a file operation (the server cannot serve ranges where they are needed, ...).</summary>
    Fatal,
}

/// <summary>
/// Why a job ended Failed, decided once where the run's exception is caught (<see cref="DownloadJob.Failure"/>).
/// <see cref="Message"/> is the text shown to the user (<see cref="DownloadJob.Error"/>); decisions read the typed fields, never the text.
/// </summary>
public sealed record JobFailure(FailureKind Kind, string Message)
{
    /// <summary>The HTTP status for <see cref="FailureKind.Http"/>; null otherwise.</summary>
    public int? HttpStatus { get; init; }
    /// <summary>For <see cref="FailureKind.SourceChanged"/>: how the source changed, until a fresh link is taken. None otherwise.</summary>
    public SourceProblem Problem { get; init; }

    /// <summary>The server refused with 401: a login would let the download go on.</summary>
    [JsonIgnore] public bool NeedsLogin => Kind == FailureKind.Http && HttpStatus == 401;

    /// <summary>The failure an exception that ended a run stands for.</summary>
    internal static JobFailure From(Exception e) => e switch
    {
        TrackFailedException t => t.Failure,
        SourceChangedException s => new(FailureKind.SourceChanged, s.Message) { Problem = s.Kind },
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden } => new(FailureKind.Http,
            "The server rejected EDM's request (HTTP 403). The link may have expired, or the site may block download tools. Try downloading it in your browser.")
            { HttpStatus = 403 },
        HttpRequestException { StatusCode: { } sc } => new(FailureKind.Http, $"HTTP {(int)sc} {sc}") { HttpStatus = (int)sc },
        RetryExhaustedException r => new(FailureKind.RetriesExhausted, r.Message),
        InsufficientSpaceException d => new(FailureKind.Disk, d.Message),
        FatalDownloadException { InnerException: IOException or UnauthorizedAccessException } f => new(FailureKind.Disk, f.Message),
        FatalDownloadException f => new(FailureKind.Fatal, f.Message),
        UnauthorizedAccessException u => new(FailureKind.Disk, u.Message),
        IOException io when IsDiskFull(io) => new(FailureKind.Disk, io.Message),
        _ => new(FailureKind.Other, e.Message),
    };

    /// <summary>ERROR_HANDLE_DISK_FULL (39) or ERROR_DISK_FULL (112).</summary>
    static bool IsDiskFull(IOException e) => (e.HResult & 0xFFFF) is 39 or 112;
}
