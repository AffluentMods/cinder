using Microsoft.Win32.SafeHandles;

namespace Cinder.Hex;

/// <summary>
/// A file on disk, opened read-only and read at any offset on demand. This is the buffer Cinder
/// uses for evidence images; the operating system's file cache keeps scrolling fast.
///
/// <para>The file is read, not mapped into memory. With a mapping, bytes that cannot be fetched
/// (a bad sector, a network share or USB drive that went away, a file cut shorter by another
/// program) are not an error the program can handle: the access ends the whole process, and the
/// open case with it.</para>
/// </summary>
public sealed class FileHexBuffer : IHexBuffer
{
    private readonly SafeFileHandle _file;

    public string DisplayName { get; }
    public long Length { get; }
    public bool IsReadOnly => true;

    public FileHexBuffer(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Length = RandomAccess.GetLength(_file);
        DisplayName = Path.GetFileName(path);
    }

    public int Read(long offset, Span<byte> destination)
    {
        if (offset < 0 || offset >= Length)
        {
            return 0;
        }
        var want = (int)Math.Min(destination.Length, Length - offset);
        var filled = 0;
        while (filled < want)
        {
            int n;
            try
            {
                n = RandomAccess.Read(_file, destination[filled..want], offset + filled);
            }
            catch (IOException)
            {
                break;      // what was read so far; a short count inside the file means "unreadable"
            }
            if (n <= 0)
            {
                break;
            }
            filled += n;
        }
        return filled;
    }

    public void Dispose() => _file.Dispose();
}
