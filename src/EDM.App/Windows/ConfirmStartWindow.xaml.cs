using System.Windows;

namespace EDM.App.Windows;

/// <summary>
/// Asks whether a download from the browser or the command line should start (Settings > Behavior, "Ask before starting a download from the browser").
/// The download is already in the list, paused; closing the window counts as Cancel.
/// </summary>
public partial class ConfirmStartWindow : Window
{
    public enum Answer { Cancel, Later, Start }

    public Answer Choice { get; private set; } = Answer.Cancel;

    public ConfirmStartWindow(DownloadJob job, AppConfig cfg)
    {
        InitializeComponent();
        Icon = AppIcon.Window;
        ThemeService.Register(this);
        NameText.Text = JobText.Name(job);
        UrlText.Text = job.Url;
        DirText.Text = string.IsNullOrEmpty(job.Request.OutputDir) ? cfg.DownloadDir : job.Request.OutputDir;
        // a download from the browser arrives while EDM is in the background: come to the front, then behave like any window
        Loaded += (_, _) => { Activate(); Topmost = false; };
    }

    void Start_Click(object s, RoutedEventArgs e) { Choice = Answer.Start; DialogResult = true; }
    void Later_Click(object s, RoutedEventArgs e) { Choice = Answer.Later; DialogResult = true; }
    void Cancel_Click(object s, RoutedEventArgs e) { Choice = Answer.Cancel; DialogResult = false; }
}
