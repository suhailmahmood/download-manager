namespace EDM.App.Services;

/// <summary>What the main window asks of the app that hosts it: the per-download window, the "when all done" action, and quitting.</summary>
public interface IAppShell
{
    void ShowProgress(DownloadJob job);
    AfterDoneAction AfterDone { get; set; }
    void ExitApp();
}
