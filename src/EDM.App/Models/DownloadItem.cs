using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace EDM.App.Models;

/// <summary>View model around a <see cref="DownloadJob"/>; <see cref="Update"/> is called from the UI timer.</summary>
/// <remarks>A job that is not active (paused, failed, completed) only re-renders when something it shows changed, so the
/// finished history costs next to nothing per tick.</remarks>
public sealed class DownloadItem : INotifyPropertyChanged, IListRow
{
    public DownloadJob Job { get; }
    string _when = "";
    string? _whenTip;
    /// <summary>Completion time for finished downloads that have one, date added for unfinished ones, local time.</summary>
    public string When { get => _when; private set => Set(ref _when, value); }
    public string? WhenTip { get => _whenTip; private set => Set(ref _whenTip, value); }
    static int _nextSeq;
    /// <summary>Order in which the list first saw the item; keeps downloads added together in their add order (the view's sort is not stable).</summary>
    public int Seq { get; } = Interlocked.Increment(ref _nextSeq);
    public DownloadItem(DownloadJob job) { Job = job; Update(); }

    public event PropertyChangedEventHandler? PropertyChanged;
    void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value; PropertyChanged?.Invoke(this, new(name));
    }

    string _name = "", _status = "", _detail = "", _state = "", _glyph = "";
    double _fraction;
    bool _canPause, _canResume, _done;
    public string Name { get => _name; private set => Set(ref _name, value); }
    public string Status { get => _status; private set => Set(ref _status, value); }
    public string Detail { get => _detail; private set => Set(ref _detail, value); }
    public string State { get => _state; private set => Set(ref _state, value); }
    public string Glyph { get => _glyph; private set => Set(ref _glyph, value); }
    public double Fraction { get => _fraction; private set => Set(ref _fraction, value); }
    public bool CanPause { get => _canPause; private set => Set(ref _canPause, value); }
    public bool CanResume { get => _canResume; private set => Set(ref _canResume, value); }
    public bool IsDone { get => _done; private set => Set(ref _done, value); }

    // what the last look at the disk found (see Probe); assumed there until a look says otherwise
    bool _fileThere = true, _folderThere = true, _canOpen, _canOpenFolder = true;
    string? _probedPath;
    bool _probed, _probedDone;
    /// <summary>Open file applies: the download finished and its file is where it was saved.</summary>
    public bool CanOpen { get => _canOpen; private set => Set(ref _canOpen, value); }
    /// <summary>Open folder applies: the file's folder exists (or no path is known yet, which opens the download folder).</summary>
    public bool CanOpenFolder { get => _canOpenFolder; private set => Set(ref _canOpenFolder, value); }
    string _openTip = "Open file", _folderTip = "Open folder";
    public string OpenTip { get => _openTip; private set => Set(ref _openTip, value); }
    public string FolderTip { get => _folderTip; private set => Set(ref _folderTip, value); }
    /// <summary>Never looked, or the file path or the finished state changed since the disk was last looked at.</summary>
    public bool NeedsProbe => !_probed || _probedPath != Job.FilePath || _probedDone != _done;

    /// <summary>Looks on disk for the file and its folder. Touches no UI state, so it can run off the UI thread.</summary>
    public (string? Path, bool Done, bool File, bool Folder) Probe()
    {
        var p = Job.FilePath; var done = _done;
        if (p == null) return (null, done, false, true);
        try
        {
            if (File.Exists(p)) return (p, done, true, true);
            return (p, done, false, Path.GetDirectoryName(p) is { } d && Directory.Exists(d));
        }
        catch { return (p, done, false, false); }
    }

    /// <summary>Applies a <see cref="Probe"/> result on the UI thread.</summary>
    public void ApplyProbe((string? Path, bool Done, bool File, bool Folder) r)
    {
        _probed = true; _probedPath = r.Path; _probedDone = r.Done; _fileThere = r.File; _folderThere = r.Folder;
        UpdateOpen();
    }

    void UpdateOpen()
    {
        CanOpen = _done && _fileThere;
        CanOpenFolder = _folderThere;
        OpenTip = _canOpen || !_done ? "Open file" : "Open file (file not found: moved or deleted)";
        FolderTip = _canOpenFolder ? "Open folder" : "Open folder (folder not found)";
    }

    /// <summary>What a job that is not active shows; while it stays the same there is nothing to re-render.</summary>
    (JobState, double, long, long, string?, string?, string?, bool, DateTime?) _settled;
    bool _hasSettled;
    JobState _shownState;

    /// <summary>Re-renders from the job; true when its state differs from the last render (the list then re-filters and re-sorts).</summary>
    public bool Update()
    {
        var j = Job;
        var st = j.State;
        if (!st.IsActive())
        {
            // speed, connections and live flag only show while downloading: they are not part of what a stopped job shows
            var key = (st, j.Fraction, j.Downloaded, j.Total, j.Error, j.FilePath, j.Request.FileName, j.SizeUnverified, j.CompletedUtc);
            if (_hasSettled && key == _settled) return false;
            _settled = key; _hasSettled = true;
        }
        else _hasSettled = false;

        Name = JobText.Name(j);
        Glyph = JobText.Glyph(Name);
        State = st.ToString();
        Fraction = st == JobState.Completed ? 1 : Math.Max(0, j.Fraction);
        CanPause = st.CanPause();
        CanResume = st.CanResume();
        IsDone = st == JobState.Completed;
        UpdateOpen();
        var when = IsDone ? j.CompletedUtc : j.CreatedUtc;
        When = when is { } w ? JobText.Stamp(w) : "";
        WhenTip = when is { } ? (IsDone ? "Completed at " : "Added at ") + When : null;

        Status = JobText.Status(j);
        Detail = JobText.Detail(j);
        bool changed = st != _shownState;
        _shownState = st;
        return changed;
    }
}
