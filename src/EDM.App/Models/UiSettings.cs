namespace EDM.App.Models;

/// <summary>Light or dark UI. Auto follows the Windows app theme live.</summary>
public enum ColorMode { Auto, Light, Dark }

/// <summary>What the Delete key does on selected downloads. Ask also doubles as "cancelled" in the prompt result.</summary>
public enum DeleteAction { Ask, ListOnly, WithFile }

/// <summary>Look-and-feel and app behavior settings (engine settings live in <see cref="AppConfig"/>).</summary>
public sealed class UiSettings
{
    public ColorMode ColorMode { get; set; } = ColorMode.Auto;
    public BackdropMode Backdrop { get; set; } = BackdropMode.Acrylic;
    /// <summary>The one color: tints the window, and the accent is a shade of it. #RRGGBB, empty = the Windows accent color.</summary>
    public string TintHex { get; set; } = "#0078D7";
    /// <summary>Tint strength 0-100 (see <see cref="ThemeResolver.TintAlpha"/>).</summary>
    public int TintOpacity { get; set; } = 25;
    public bool CloseToTray { get; set; } = true;
    public DeleteAction DeleteAction { get; set; } = DeleteAction.Ask;
    /// <summary>List order: newest, oldest, name, size.</summary>
    public string Sort { get; set; } = "newest";
    /// <summary>List row size: 0 regular, 1 compact, 2 dense.</summary>
    public int ListDensity { get; set; } = 1;
    /// <summary>A tray banner when a download or a batch fails.</summary>
    public bool Notifications { get; set; } = true;
    /// <summary>A small window with the finished file, which can be dragged out to move or copy it.</summary>
    public bool CompletionWindow { get; set; } = true;
    public bool WatchClipboard { get; set; } = true;
    /// <summary>Ask before a download from the browser or the command line starts (see <see cref="DownloadManager.ConfirmStarts"/>).</summary>
    public bool ConfirmStart { get; set; }
    /// <summary>Open a progress window when a download is added.</summary>
    public bool ShowProgressWindow { get; set; } = true;
    /// <summary>The Details section of the progress window is expanded.</summary>
    public bool ProgressDetailsOpen { get; set; }
    public double Width { get; set; } = 1000;
    public double Height { get; set; } = 640;

    /// <summary>A copy of every setting, to restore with <see cref="CopyFrom"/> when a live preview is cancelled.</summary>
    public UiSettings Clone() => (UiSettings)MemberwiseClone();

    /// <summary>Overwrites every setting with the values of another instance (the object identity is kept).</summary>
    public void CopyFrom(UiSettings o)
    {
        foreach (var p in typeof(UiSettings).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance)) if (p.CanWrite) p.SetValue(this, p.GetValue(o));
    }

    /// <summary>The settings in effect: every window reads them from here, and the settings window edits this instance.</summary>
    public static UiSettings Current { get; set; } = new();

    /// <summary>The "ui" section of <see cref="SettingsFile"/>.</summary>
    public static UiSettings Load() => SettingsFile.Read<UiSettings>("ui");

    /// <summary>Writes the "ui" section. Throws when it cannot.</summary>
    public void Save() => SettingsFile.Write("ui", this);

    /// <summary><see cref="Save"/>, telling the user in a dialog when it fails.</summary>
    public void SaveOrReport(System.Windows.Window? owner)
    {
        try { Save(); }
        catch (Exception e) { DialogWindow.Info(owner, "Settings could not be saved", e.Message); }
    }
}

/// <summary>
/// The Settings window's live preview of the look: changes apply to <see cref="UiSettings.Current"/> as they are made, and
/// <see cref="Revert"/> puts back what was there when the window opened unless <see cref="Keep"/> was called.
/// </summary>
public sealed class UiPreview(UiSettings live)
{
    readonly UiSettings _orig = live.Clone();
    bool _kept;

    public UiSettings Live => live;

    /// <summary>The previewed values stay (they were saved).</summary>
    public void Keep() => _kept = true;

    /// <summary>Undoes the preview, unless it was kept.</summary>
    public void Revert()
    {
        if (_kept) return;
        live.CopyFrom(_orig);
        ThemeService.Changed();
    }
}
