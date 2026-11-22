using System.Diagnostics;

namespace EDM.App.Services;

/// <summary>Opens files and folders the way Explorer would. A failure (no app for the file, a vanished path) is ignored.</summary>
public static class ShellOpen
{
    /// <summary>Opens the file with the app Windows has for it.</summary>
    public static void OpenFile(string path) => Run(() => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }));

    /// <summary>Opens an Explorer window on the file's folder with the file selected.</summary>
    public static void Reveal(string path) => Run(() => Process.Start("explorer.exe", $"/select,\"{path}\""));

    /// <summary>Opens an Explorer window on the folder; with <paramref name="create"/>, makes the folder first if it is missing.</summary>
    public static void OpenFolder(string dir, bool create = false) => Run(() =>
    {
        if (create) Directory.CreateDirectory(dir);
        return Process.Start("explorer.exe", $"\"{dir}\"");
    });

    /// <summary>
    /// Shows the file in Explorer: selected when it exists, else its folder when that exists, else <paramref name="fallbackDir"/>
    /// when one is given.
    /// </summary>
    public static void ShowInFolder(string? path, string? fallbackDir = null)
    {
        if (path != null && File.Exists(path)) Reveal(path);
        else if (path != null && Path.GetDirectoryName(path) is { } dir && Directory.Exists(dir)) OpenFolder(dir);
        else if (fallbackDir != null) OpenFolder(fallbackDir);
    }

    static void Run(Func<Process?> start)
    {
        try { start()?.Dispose(); } catch { }
    }
}
