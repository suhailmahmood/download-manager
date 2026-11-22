using System.Text.Json;

namespace EDM.Downloads;

/// <summary>
/// The batches that were started (<see cref="BatchEntry"/>), kept in batches.json so the list outlives the downloads in them.
/// A file that cannot be parsed is never overwritten: it is moved to batches.json.bad (an older one is replaced), the list starts
/// empty and <see cref="Problem"/> says so. A file that cannot be read at all is left alone, and nothing is saved over it.
/// </summary>
public static class BatchHistory
{
    public const string Name = "batches.json";
    public const string BadName = "batches.json.bad";
    const int Max = 100;
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    static string? _dir;
    static List<BatchEntry>? _list;
    static bool _unreadable;

    /// <summary>The folder of batches.json; default <see cref="AppConfig.Dir"/>. Setting it drops the list read so far (tests use a folder of their own).</summary>
    internal static string Dir
    {
        get => _dir ?? AppConfig.Dir;
        set { _dir = value; _list = null; _unreadable = false; Problem = null; }
    }

    static string FilePath => Path.Combine(Dir, Name);

    /// <summary>What went wrong reading batches.json (damaged file set aside, file unreadable); null when nothing did.</summary>
    public static string? Problem { get; private set; }

    public static IReadOnlyList<BatchEntry> All => _list ??= Load();

    static List<BatchEntry> Load()
    {
        var path = FilePath;
        try
        {
            if (!File.Exists(path)) return new();
            return JsonSerializer.Deserialize<List<BatchEntry>>(File.ReadAllText(path)) ?? new();
        }
        catch (JsonException)
        {
            var bad = Path.Combine(Dir, BadName);
            try
            {
                File.Move(path, bad, overwrite: true);
                Problem = $"{path} was damaged, so the batch list starts empty. The damaged file was kept as:\n{bad}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                _unreadable = true;
                Problem = $"{path} was damaged and could not be set aside ({e.Message}). New batches are not saved until EDM restarts.";
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _unreadable = true;
            Problem = $"{path} could not be read ({e.Message}). New batches are not saved until EDM restarts.";
        }
        return new();
    }

    public static void Add(BatchEntry e)
    {
        var l = (List<BatchEntry>)All;
        l.Add(e);
        if (l.Count > Max) l.RemoveRange(0, l.Count - Max);
        Save();
    }

    public static void Clear() { ((List<BatchEntry>)All).Clear(); Save(); }

    static void Save()
    {
        if (_unreadable) return; // the file on disk may still hold the user's history
        try
        {
            Directory.CreateDirectory(Dir);
            DurableFile.Write(FilePath, JsonSerializer.Serialize(_list, Indented));
        }
        catch { }
    }
}
