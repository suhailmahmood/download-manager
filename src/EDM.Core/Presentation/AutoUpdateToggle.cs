namespace EDM.Presentation;

/// <summary>
/// The Settings window's "update tools automatically" box, over the tools of a <see cref="SettingsDraft"/>. Only EDM's own copies
/// are updated, so the box is usable only while at least one tool is set to EDM's own copy, and shows off otherwise (the saved
/// setting stays as it was, and shows again once a tool is back on EDM's own copy).
/// No UI types: the window shows <see cref="Enabled"/> and <see cref="Checked"/>, and Save stores what <see cref="Save"/> decides.
/// </summary>
public sealed class AutoUpdateToggle
{
    readonly SettingsDraft _draft;
    readonly bool _saved;
    /// <summary>The configured path of each tool when the window opened, to tell a tool newly switched to EDM's own copy.</summary>
    readonly string[] _openedWith;
    bool _wanted;

    /// <param name="saved">The setting as saved.</param>
    public AutoUpdateToggle(SettingsDraft draft, bool saved)
    {
        _draft = draft;
        _saved = _wanted = saved;
        _openedWith = Tools.Select(t => t.Configured).ToArray();
    }

    ManagedTool[] Tools => new[] { _draft.Ffmpeg, _draft.YtDlp, _draft.Deno };

    /// <summary>At least one tool is set to EDM's own copy, the only kind updated automatically.</summary>
    public bool Enabled => Tools.Any(t => t.Source == ToolSource.Own);

    /// <summary>What the box shows: the setting while enabled, off while not.</summary>
    public bool Checked => Enabled && _wanted;

    /// <summary>The user set the box.</summary>
    public void Click(bool on) => _wanted = on;

    /// <summary>
    /// What Save stores, and whether a check should start right away: the updater works from the saved settings, so a copy not
    /// downloaded yet is downloaded now (even with automatic updates off), and with them on, a tool just switched to EDM's own
    /// copy, or the box just turned on, is checked now rather than in up to 8 hours. Call once the draft holds what is being saved.
    /// </summary>
    public (bool Auto, bool CheckNow) Save()
    {
        var tools = Tools;
        bool switched = tools.Where((t, i) => t.Source == ToolSource.Own
            && !string.Equals(t.Configured, _openedWith[i], StringComparison.OrdinalIgnoreCase)).Any();
        bool missing = tools.Any(t => t.Source == ToolSource.Own && t.Effective == null);
        return (_wanted, missing || _wanted && (!_saved || switched));
    }
}
