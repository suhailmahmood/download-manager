using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace EDM.App.Services;

/// <summary>
/// The app icon, app.ico (16 to 256 px), embedded as a resource. It is also the exe's icon (ApplicationIcon in the project).
/// </summary>
public static class AppIcon
{
    static readonly Uri Source = new("pack://application:,,,/app.ico");

    /// <summary>For a window's title bar and taskbar button; Windows picks the frame that fits.</summary>
    public static ImageSource Window { get; } = BitmapFrame.Create(Source);

    /// <summary>For the tray: the icon's frame for the small-icon size at the current scaling.</summary>
    public static System.Drawing.Icon ToTrayIcon()
    {
        using var s = Application.GetResourceStream(Source).Stream;
        return new System.Drawing.Icon(s, System.Windows.Forms.SystemInformation.SmallIconSize);
    }
}
