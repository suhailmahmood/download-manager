using System.Diagnostics;
using System.Windows;

namespace EDM.App.Windows;

/// <summary>
/// Modal wait for a fresh link to a failed download whose link now returns a web page. While it is open, a download the
/// browser extension sends is taken as the candidate (the browser's own copy is cancelled and no new job is made); a pasted
/// link works too. A candidate of the same size whose already-downloaded pieces match continues the job; anything else
/// is a different file and the user decides whether to start from the beginning.
/// </summary>
public partial class RelinkWindow : Window
{
    readonly DownloadManager _mgr;
    readonly DownloadJob _job;
    readonly string _pageUrl;
    readonly CancellationTokenSource _cts = new();
    int _busy; // 1 while a candidate is being checked; claimed atomically because the extension's capture arrives on another thread
    volatile bool _closed;

    public RelinkWindow(DownloadManager mgr, DownloadJob job)
    {
        InitializeComponent();
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        _mgr = mgr; _job = job;
        FileText.Text = job.FilePath != null ? System.IO.Path.GetFileName(job.FilePath) : job.Url;
        var referrer = job.Request.Referrer;
        bool hasPage = Intake.IsHttp(referrer);
        _pageUrl = hasPage ? referrer! : job.Url;
        Info.Text = hasPage
            ? "The saved URL has expired or now shows a web page. Open the page this download came from and initiate the download again - EDM will pick up the download and continue from where it stopped."
            : "The saved URL has expired or now shows a web page, and the page this download came from is not known. Open the saved URL, or the page you started the download from, and initiate the download again - EDM will pick up the download and continue from where it stopped.";
        Loaded += (_, _) => _mgr.CaptureHook = Capture;
        Closed += (_, _) => { _closed = true; _mgr.CaptureHook = null; _cts.Cancel(); };
    }

    /// <summary>
    /// The extension's download. Taken only when it can be the one waited for: not while another candidate is being checked, not after the window
    /// closed, and not when it names a different file than this job's. Anything else is left to become a download of its own.
    /// </summary>
    bool Capture(DownloadRequest rq)
    {
        if (_closed) return false;
        var mine = _job.FilePath != null ? System.IO.Path.GetFileName(_job.FilePath) : _job.Request.FileName;
        if (!string.IsNullOrWhiteSpace(rq.FileName) && !string.IsNullOrWhiteSpace(mine) && !string.Equals(rq.FileName, mine, StringComparison.OrdinalIgnoreCase)) return false;
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return false;
        Dispatcher.BeginInvoke(() => _ = Check(rq));
        return true;
    }

    void Open_Click(object s, RoutedEventArgs e)
    {
        try { using var p = Process.Start(new ProcessStartInfo(_pageUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = "Could not open the browser: " + ex.Message; }
    }

    void Use_Click(object s, RoutedEventArgs e)
    {
        var url = UrlBox.Text.Trim();
        if (!Intake.IsHttp(url)) { Status.Text = "Enter a valid http(s) URL."; return; }
        var rq = new DownloadRequest { Url = url, Referrer = _job.Request.Referrer, UserAgent = _job.Request.UserAgent, Cookie = _job.Request.Cookie };
        if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return; // one candidate at a time
        _ = Check(rq);
    }

    /// <summary>Checks one candidate; the caller has already claimed <see cref="_busy"/>.</summary>
    async Task Check(DownloadRequest rq)
    {
        UseBtn.IsEnabled = false;
        Status.Text = "Checking the new URL ...";
        try
        {
            var m = await _mgr.CompareSourceAsync(_job, rq, _cts.Token);
            if (m.Same)
            {
                if (!m.Verified)
                    DialogWindow.Info(this, "Could not verify the file", "The server does not allow reading parts of the file, so only the size was compared. EDM will continue the download with the new URL.");
                DialogResult = _mgr.Relink(_job, rq, RelinkKind.SameFile); // false: the job was resumed, removed or changed meanwhile
                return;
            }
            if (ResumeFlow.AskStartOver(this, _job, m))
                _mgr.Relink(_job, rq, RelinkKind.StartOver);
            DialogResult = false; // kept: the job stays Failed with its partial
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Status.Text = "Could not check the new URL: " + ex.Message + ". Waiting for another one.";
            Volatile.Write(ref _busy, 0); UseBtn.IsEnabled = true;
        }
    }
}
