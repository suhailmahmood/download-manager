using System.Diagnostics;

namespace EDM.App.Services;

/// <summary>The system side of the "when all done" actions: sleep, hibernate, and a shutdown that can still be called off.</summary>
public static class PowerActions
{
    /// <summary>Run the system part of the action. Shutdown waits 60 s so it can still be canceled (<c>shutdown /a</c>).</summary>
    public static void RunSystem(AfterDoneAction a)
    {
        switch (a)
        {
            case AfterDoneAction.Shutdown: Sh("shutdown.exe", "/s /t 60 /c \"Easy Download Manager: downloads finished\""); break;
            case AfterDoneAction.Hibernate: Sh("shutdown.exe", "/h"); break;
            case AfterDoneAction.Sleep: Task.Run(() => System.Windows.Forms.Application.SetSuspendState(System.Windows.Forms.PowerState.Suspend, false, false)); break;
        }
    }

    public static void CancelPending() => Sh("shutdown.exe", "/a");

    static void Sh(string exe, string args)
    {
        try { using var p = Process.Start(new ProcessStartInfo(exe, args) { CreateNoWindow = true, UseShellExecute = false }); } catch { }
    }
}
