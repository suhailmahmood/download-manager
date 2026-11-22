namespace EDM.Presentation;

/// <summary>
/// The Settings window's "update tools automatically" box, over the tools of a <see cref="SettingsDraft"/>. Only EDM's own copies
/// are updated, so the box is usable only while at least one tool is set to EDM's own copy, and shows off otherwise.
/// The saved setting is on, off, or never set (null); while it is never set, the first tool the user sets up as EDM's own copy
/// (downloaded in the window, or switched to it by Save) turns it on, unless the user clicked the box in this window.
/// No UI types: the window shows <see cref="Enabled"/> and <see cref="Checked"/>, and Save stores what <see cref="Save"/> decides.
/// </summary>
public sealed class AutoUpdateToggle
{
    readonly SettingsDraft _draft;
    readonly bool? _saved;
    /// <summary>The configured path of each tool when the window opened, to tell a tool newly switched to EDM's own copy.</summary>
    readonly string[] _openedWith;
    bool _touched, _setUp, _wanted;

    /// <param name="saved">The setting as saved: on, off, or null when never set.</param>
    public AutoUpdateToggle(SettingsDraft draft, bool? saved)
    {
        _draft = draft;
        _saved = saved;
        _wanted = saved == true;
        _openedWith = Tools.Select(t => t.Configured).ToArray();
    }

    ManagedTool[] Tools => new[] { _draft.Ffmpeg, _draft.YtDlp, _draft.Deno };

    /// <summary>At least one tool is set to EDM's own copy, the only kind updated automatically.</summary>
    public bool Enabled => Tools.Any(t => t.Source == ToolSource.Own);

    /// <summary>What the box shows: what it stands for while enabled, off while not.</summary>
    public bool Checked => Enabled && _wanted;

    /// <summary>The user set the box. A tool set up later in this window no longer turns it on.</summary>
    public void Click(bool on) { _touched = true; _wanted = on; }

    /// <summary>A tool was just downloaded as EDM's own copy in the window: the box turns on while the setting was never set and the box was not clicked.</summary>
    public void ToolSetUp()
    {
        if (_saved != null || _touched) return;
        _setUp = true;
        _wanted = true;
    }

    /// <summary>
    /// What Save stores, and whether a check should start right away (the updater works from the saved settings, so a tool just
    /// switched to EDM's own copy is checked now, not in up to 8 hours). Call once the draft holds what is being saved.
    /// With no tool on EDM's own copy there is nothing to update: a setting that was on is saved off, as the box shows.
    /// </summary>
    public (bool? Auto, bool CheckNow) Save()
    {
        // a tool counts as set up when Save switches it to EDM's own copy and the file is there
        var tools = Tools;
        bool switched = tools.Where((t, i) => t.Source == ToolSource.Own && t.Effective != null
            && !string.Equals(t.Configured, _openedWith[i], StringComparison.OrdinalIgnoreCase)).Any();
        if (switched) ToolSetUp();
        bool wasOn = _saved == true;
        bool? auto = !Enabled ? (wasOn ? false : _saved) : _touched || _setUp ? _wanted : _saved;
        return (auto, auto == true && (!wasOn || switched));
    }
}
