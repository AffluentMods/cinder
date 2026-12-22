namespace Cinder.Hex;

/// <summary>
/// Random-access byte source backing the hex viewer. Implementations may be in memory or read a
/// file. Reads are synchronous because the viewer renders on the UI thread and must produce
/// visible rows within milliseconds.
/// </summary>
public interface IHexBuffer : IDisposable
{
    long Length { get; }
    string DisplayName { get; }
    bool IsReadOnly { get; }

    /// <summary>
    /// Copies bytes from <paramref name="offset"/> and returns how many. It may return fewer than
    /// asked for; ask again for the rest. Zero before <see cref="Length"/> means the bytes there
    /// cannot be read. Never throws for unreadable bytes.
    /// </summary>
    int Read(long offset, Span<byte> destination);
}

public static class HexBufferExtensions
{
    /// <summary>
    /// Fills <paramref name="destination"/>, for callers whose answer covers every byte (a hash,
    /// a search).
    /// </summary>
    /// <exception cref="IOException">Some of the bytes cannot be read. The message says where.</exception>
    public static void ReadExactly(this IHexBuffer buffer, long offset, Span<byte> destination)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        var filled = 0;
        while (filled < destination.Length)
        {
            var n = buffer.Read(offset + filled, destination[filled..]);
            if (n <= 0)
            {
                throw new IOException($"the file could not be read at 0x{offset + filled:X}");
            }
            filled += n;
        }
    }
}
