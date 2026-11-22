using System.Text.Json;
using System.Text.Json.Nodes;

namespace EDM.Settings;

/// <summary>
/// settings.json in <see cref="AppConfig.Dir"/> (or a given folder): one file with a section per owner ("engine" for
/// <see cref="AppConfig"/>, "ui" for the GUI's look and behavior). The GUI and the CLI can both write it, so every read and
/// save runs under a named mutex and a save re-reads the file and replaces only its own section.
/// </summary>
/// <remarks>
/// A file that cannot be parsed is never overwritten: it is moved to settings.json.bad (an older one is replaced), the settings
/// start from defaults and <see cref="Problem"/> says so, for the host to show.
/// </remarks>
public static class SettingsFile
{
    public const string Name = "settings.json";
    public const string BadName = "settings.json.bad";
    static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    static string PathIn(string? dir) => Path.Combine(dir ?? AppConfig.Dir, Name);

    /// <summary>False until something has been saved: the app has never been configured.</summary>
    public static bool Exists => File.Exists(PathIn(null));

    /// <summary>What went wrong the last time settings were read in this process (damaged file set aside, unreadable section); null when nothing did.</summary>
    public static string? Problem { get; private set; }

    /// <summary>The section deserialized, or a new <typeparamref name="T"/> when the file or section is missing or cannot be read (see <see cref="Problem"/>).</summary>
    public static T Read<T>(string section, string? dir = null) where T : new()
    {
        JsonNode? node;
        try { node = Locked(() => Root(dir))[section]; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Problem = $"{PathIn(dir)} could not be read ({e.Message}). Default settings are used.";
            return new T();
        }
        if (node == null) return new T();
        try { return node.Deserialize<T>(Json) ?? new T(); }
        catch (JsonException e)
        {
            Problem = $"The \"{section}\" settings in {PathIn(dir)} could not be read ({e.Message}). Defaults are used and replace them at the next save.";
            return new T();
        }
    }

    /// <summary>Replaces one section and keeps the others as they are on disk. Throws when the file cannot be written.</summary>
    public static void Write<T>(string section, T value, string? dir = null) => Locked(() =>
    {
        Directory.CreateDirectory(dir ?? AppConfig.Dir);
        var root = Root(dir);
        root[section] = JsonSerializer.SerializeToNode(value, Json);
        DurableFile.Write(PathIn(dir), root.ToJsonString(Json));
        return root;
    });

    /// <summary>The parsed file, an empty object when there is none. A file that does not parse is moved to <see cref="BadName"/> first. Call under the mutex.</summary>
    static JsonObject Root(string? dir)
    {
        var path = PathIn(dir);
        if (!File.Exists(path)) return new();
        try { if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject o) return o; }
        catch (JsonException) { }
        var bad = Path.Combine(Path.GetDirectoryName(path)!, BadName);
        File.Move(path, bad, overwrite: true); // throws (and nothing is written) when it cannot be set aside
        Problem = $"{path} was damaged, so EDM started with default settings. The damaged file was kept as:\n{bad}";
        return new();
    }

    static JsonObject Locked(Func<JsonObject> body)
    {
        using var m = new Mutex(false, @"Local\EDM-settings" + Instance.Suffix);
        bool owned;
        try { owned = m.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { owned = true; } // the last holder died: the mutex is ours now
        if (!owned) throw new IOException($"{Name} is busy: another EDM process held it for more than 5 seconds.");
        try { return body(); }
        finally { m.ReleaseMutex(); }
    }
}
