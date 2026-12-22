namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// Reads forward through another stream and remembers how far it got. The framework's gzip
/// reader and the tar reader both treat a file that breaks off as one that simply ended; the
/// length read, and whether the end was run into, are what tell the two apart.
/// </summary>
internal sealed class TrackedStream(Stream inner) : Stream
{
    public long Total { get; private set; }

    /// <summary>True once a read asked for more and there was nothing left.</summary>
    public bool HitEnd { get; private set; }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = inner.Read(buffer);
        Total += n;
        HitEnd |= n == 0 && buffer.Length > 0;
        return n;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => Total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
