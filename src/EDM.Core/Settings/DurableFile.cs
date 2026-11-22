using System.Text;

namespace EDM.Settings;

/// <summary>Replaces a file so that a crash or power cut leaves either the old content or the new one, never a torn or empty file.</summary>
static class DurableFile
{
    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="text"/> (UTF-8): written to <c>path.tmp</c>, flushed to disk, then
    /// moved over <paramref name="path"/>. Throws when it cannot.
    /// </summary>
    public static void Write(string path, string text)
    {
        var tmp = path + ".tmp";
        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write))
        {
            f.Write(Encoding.UTF8.GetBytes(text));
            f.Flush(true); // on disk before the move
        }
        File.Move(tmp, path, overwrite: true);
    }
}
