namespace EDM.Presentation;

/// <summary>
/// The texts of the progress window for one look at a job: the window title, the big percentage and the line beside it, and
/// the details (downloaded, speed, time left or taken, connections). No UI types: the window only puts them on screen.
/// </summary>
public sealed record ProgressView(
    string Name, string Title, double Fraction, string Percent, string Status,
    string Done, string Speed, string EtaLabel, string Eta, string Connections)
{
    /// <summary>What the texts are made from: a job's state at one moment.</summary>
    /// <param name="Got">Bytes on disk: the live count while downloading, else the saved count.</param>
    /// <param name="Connections">Connections per track the job runs with (its own count, else the configured one).</param>
    public readonly record struct Facts(
        JobState State, string Name, double Fraction, bool Live, bool SizeUnverified,
        long Got, long ExpectedTotal, long Total, double Speed, int SpeedLimitKBps,
        DateTime CreatedUtc, DateTime? CompletedUtc, int ActiveConnections, int RunningTracks, int Connections);

    /// <summary>The view of <paramref name="j"/> as it is now; <paramref name="connections"/> as in <see cref="Facts.Connections"/>.</summary>
    public static ProgressView Of(DownloadJob j, int connections)
    {
        var st = j.State;
        bool downloading = st == JobState.Downloading;
        return Of(new Facts(st, JobText.Name(j), j.Fraction, j.IsLive, j.SizeUnverified,
            downloading ? j.LiveDownloaded : j.Downloaded, j.ExpectedTotal, j.Total, j.Speed, j.SpeedLimitKBps,
            j.CreatedUtc, j.CompletedUtc, downloading ? j.ActiveConnections : 0, downloading ? j.RunningTracks : 1, connections));
    }

    public static ProgressView Of(Facts f)
    {
        var st = f.State;
        bool finished = st == JobState.Completed;
        double fraction = finished ? 1 : Math.Max(0, f.Fraction);
        var name = f.Name;
        var status = JobText.Status(st, f.Fraction, f.Live, f.SizeUnverified);
        long got = f.Got;
        var size = JobText.Progress(got, f.ExpectedTotal);
        var took = finished && f.CompletedUtc is { } doneAt ? doneAt - f.CreatedUtc : TimeSpan.Zero;
        return new ProgressView(
            Name: name,
            Title: finished ? "Completed: " + name : f.Fraction >= 0 ? $"{f.Fraction:P0}  {name}" : name,
            Fraction: fraction,
            Percent: f.Fraction >= 0 || finished ? fraction.ToString("P1") : "",
            // the percentage is the big number; beside it the sizes, or the state while there are none to show
            Status: st switch
            {
                JobState.Downloading or JobState.Completed => got > 0 ? size : status,
                JobState.Paused => got > 0 ? "Paused · " + size : status,
                _ => status,
            },
            // the sizes as beside the bar, plus what is still to come
            Done: finished ? JobText.Size(f.Total)
                : got <= 0 && f.ExpectedTotal <= 0 ? "-"
                : f.ExpectedTotal > got ? $"{size}  ·  {JobText.Size(f.ExpectedTotal - got)} left" : size,
            Speed: st == JobState.Downloading && f.Speed > 0
                ? JobText.Speed(f.Speed) + (f.SpeedLimitKBps > 0 ? $"  (capped at {f.SpeedLimitKBps} KB/s)" : "")
                : finished && f.Total > 0 && took.TotalSeconds >= 1 ? JobText.Speed(f.Total / took.TotalSeconds) + " average" : "-",
            EtaLabel: finished ? "Time taken" : "Time left",
            Eta: finished
                ? f.CompletedUtc is { } ? JobText.Duration(took) : "-"
                : st == JobState.Downloading && JobText.Eta(got, f.ExpectedTotal, f.Speed) is { Length: > 0 } eta ? eta : "-",
            // a video+audio download runs both tracks at once, each with the full connection count; a finished track uses none
            Connections: st == JobState.Downloading ? $"{f.ActiveConnections} of {f.Connections * f.RunningTracks}" : "-");
    }
}
