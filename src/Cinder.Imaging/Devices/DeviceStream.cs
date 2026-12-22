using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Cinder.Imaging;

/// <summary>
/// A raw device opened for reading, with its real size. An ordinary file stream reports a
/// device as having no length, and without one nobody can tell a complete image from one that
/// ended because the disk was pulled out.
///
/// <para>There is no buffer in between. With one, a single-sector read during damage recovery is
/// really a buffer-sized read ahead: it fails for every readable sector that precedes a bad one,
/// and those sectors are then zero-filled as if they were bad too.</para>
/// </summary>
internal sealed class DeviceStream : Stream
{
    private readonly SafeFileHandle _handle;
    private readonly long? _length;
    private long _position;

    private DeviceStream(SafeFileHandle handle, long? length)
    {
        _handle = handle;
        _length = length;
    }

    public static DeviceStream Open(string path)
    {
        var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        try
        {
            return new DeviceStream(handle, LengthOf(handle));
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static long? LengthOf(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            // A volume is served by its file system, which stops reads at its own idea of the
            // end, short of the last sectors of the partition. This switches that check off for
            // this handle. It fails on a whole disk, where there is nothing to switch off.
            WindowsDisks.AllowReadsToTheEnd(handle);
            return WindowsDisks.LengthOf(handle);
        }
        if (OperatingSystem.IsLinux())
        {
            // The position is not used for reading (every read names its offset), so moving it
            // to the end to learn the size disturbs nothing.
            var end = Seek(handle.DangerousGetHandle().ToInt32(), 0, 2);
            GC.KeepAlive(handle);
            return end > 0 ? end : null;
        }
        return null;
    }

    [DllImport("libc", EntryPoint = "lseek", SetLastError = true)]
    private static extern long Seek(int fd, long offset, int whence);

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length ?? throw new NotSupportedException("The device does not report its size.");
    public override long Position { get => _position; set => _position = value; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = RandomAccess.Read(_handle, buffer, _position);
        _position += n;
        return n;
    }

    /// <summary>
    /// The base class would copy through a second buffer. A read in progress cannot be stopped,
    /// whatever the token says: the handle is synchronous, and the disk answers when it answers.
    /// </summary>
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
        new(Task.Run(() => Read(buffer.Span), cancellationToken));

    public override long Seek(long offset, SeekOrigin origin) => _position = origin switch
    {
        SeekOrigin.Begin => offset,
        SeekOrigin.Current => _position + offset,
        _ => Length + offset,
    };

    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _handle.Dispose();
        }
        base.Dispose(disposing);
    }
}
