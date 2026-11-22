using System.Windows;

namespace EDM.App.Services;

/// <summary>
/// Resuming by hand: presents what <see cref="DownloadManager.ResumeByHandAsync"/> needs from the user. An expired link opens
/// <see cref="RelinkWindow"/>, a replaced file asks whether to start over, a check that could not reach the server says so.
/// The rules (which jobs resume, when the server is asked, when an answer still applies) live in the manager.
/// </summary>
static class ResumeFlow
{
    public static async void Resume(DownloadManager mgr, DownloadJob job, Window? owner)
    {
        try
        {
            var dispatcher = owner?.Dispatcher ?? Application.Current.Dispatcher;
            var r = await mgr.ResumeByHandAsync(job, now => dispatcher.InvokeAsync(() => AskStartOver(owner, job, now)).Task);
            switch (r.Step)
            {
                case ResumeStep.NeedsLink:
                    new RelinkWindow(mgr, job) { Owner = Live(owner) }.ShowDialog();
                    break;
                case ResumeStep.CheckFailed:
                    DialogWindow.Info(Live(owner), "Could not check the file",
                        $"EDM could not ask the server whether the file is still the same ({r.Error}). The download was left as it is; try again later.");
                    break;
            }
        }
        catch (Exception e) { try { DialogWindow.Info(Live(owner), "Could not resume", e.Message); } catch { } }
    }

    static Window? Live(Window? owner) => owner is { IsLoaded: true } ? owner : null;

    /// <summary>The "different file" question: both files side by side, then Start over or Cancel. True for Start over.</summary>
    public static bool AskStartOver(Window? owner, DownloadJob job, SourceMatch? now)
    {
        owner = Live(owner);
        var original = job.FilePath != null ? System.IO.Path.GetFileName(job.FilePath) : job.Url;
        var body = new List<(string, bool)>
        {
            ("Original file: ", true), ($"{Describe(original, job.Total)}, {JobText.Size(job.Downloaded)} downloaded", false),
        };
        if (now is { } m)
        {
            body.Add(("\n", false));
            body.Add(("New File: ", true));
            body.Add((m.Name != null ? Describe(m.Name, m.Size) : "not a downloadable file", false));
        }
        body.Add(("\n\nTo continue with the new file, click Start over. This will need to be downloaded from the beginning.", false));
        return DialogWindow.AskRuns(owner, "Different file", body, "Start over", "Cancel");
    }

    static string Describe(string name, long size) => size > 0 ? $"{name} ({JobText.Size(size)})" : $"{name} (size unknown)";
}
