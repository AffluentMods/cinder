namespace Cinder.Imaging;

/// <summary>
/// Writes that have to survive a power cut. <see cref="FileStream.Flush()"/> hands data to the
/// operating system, which may keep it in memory for a while; renaming a file to its final name
/// at that point can leave a finished-looking image whose last megabytes were never stored.
/// </summary>
internal static class Durable
{
    /// <summary>Test seam: receives the path of every file that was flushed to the medium, in this flow.</summary>
    internal static readonly AsyncLocal<Action<string>?> Observer = new();

    /// <summary>Forces everything written to <paramref name="file"/> onto the storage medium.</summary>
    public static void FlushToDisk(FileStream file)
    {
        file.Flush(flushToDisk: true);
        Observer.Value?.Invoke(file.Name);
    }

    /// <summary>
    /// Replaces a small text file in one step: written beside it, flushed, then renamed over it,
    /// so a crash leaves either the old text or the new text and never half of one.
    /// </summary>
    public static void WriteText(string path, string text)
    {
        var temp = path + ".tmp";
        using (var f = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            f.Write(System.Text.Encoding.UTF8.GetBytes(text));
            FlushToDisk(f);
        }
        File.Move(temp, path, overwrite: true);
    }
}
