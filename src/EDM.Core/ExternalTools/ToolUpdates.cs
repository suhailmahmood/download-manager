namespace EDM.ExternalTools;

/// <summary>
/// Automatic updates of EDM's own tool copies: whether they are on, and which tools were updated without the user seeing it yet.
/// Kept in its own "toolUpdates" section of settings.json, apart from the app's UI settings, so the Settings window's
/// live preview (which puts the UI settings back on Cancel) never undoes what the background updater recorded.
/// </summary>
public sealed class ToolUpdates
{
    /// <summary>On, off, or null when never set: the first tool the user sets up turns it on.</summary>
    public bool? Auto { get; set; }

    /// <summary>Tool name to the local date of an automatic update the Tools tab has not shown yet.</summary>
    public Dictionary<string, DateTime> PendingNotices { get; set; } = new();

    static ToolUpdates? _current;
    /// <summary>The one instance the app uses; touch it on the UI thread only.</summary>
    public static ToolUpdates Current => _current ??= SettingsFile.Read<ToolUpdates>("toolUpdates");

    /// <summary>Writes the section; a failure is ignored (the worst case is a notice shown again, or the toggle reverting).</summary>
    public void Save()
    {
        try { SettingsFile.Write("toolUpdates", this); } catch { }
    }

    /// <summary>"Updated today", "Updated yesterday" or "Updated on Nov 12".</summary>
    public static string Label(DateTime day)
    {
        var days = (DateTime.Today - day.Date).Days;
        return days <= 0 ? "Updated today" : days == 1 ? "Updated yesterday" : "Updated on " + day.ToString("MMM d");
    }
}
