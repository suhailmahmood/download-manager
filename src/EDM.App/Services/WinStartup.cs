using Microsoft.Win32;

namespace EDM.App.Services;

/// <summary>"Start with Windows": a per-user Run entry that launches the app hidden in the tray.</summary>
public static class WinStartup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run"; static readonly string Name = "EasyDownloadManager" + Instance.Suffix;
    static string Command => $"\"{Environment.ProcessPath}\" --background";

    public static bool IsEnabled()
    {
        try { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(Name) is string; } catch { return false; }
    }

    /// <summary>Adds or removes the Run entry. Throws when the registry cannot be written.</summary>
    public static void Set(bool on)
    {
        using var k = Registry.CurrentUser.CreateSubKey(Key);
        if (on) k.SetValue(Name, Command); else k.DeleteValue(Name, false);
    }

    /// <summary>If enabled, make sure the entry points at the exe that is running now (the app folder may have moved).</summary>
    public static void Refresh()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Key, true);
            if (k?.GetValue(Name) is string v && v != Command) k.SetValue(Name, Command);
        }
        catch { }
    }
}
