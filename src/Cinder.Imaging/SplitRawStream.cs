using System.Globalization;

namespace Cinder.Imaging;

/// <summary>
/// A raw image that was written in numbered pieces (<c>disk.001</c>, <c>disk.002</c>, ...)
/// presented as the one disk it is. Taking only the first piece would image, verify or convert
/// a fraction of the evidence and report success.
/// </summary>
internal sealed class SplitRawStream : Stream
{
    private readonly List<FileStream> _parts;
    private readonly long[] _starts;
    private long _position;

    private SplitRawStream(List<FileStream> parts)
    {
        _parts = parts;
        _starts = new long[parts.Count + 1];
        for (int i = 0; i < parts.Count; i++)
        {
            _starts[i + 1] = _starts[i] + parts[i].Length;
        }
    }

    /// <summary>
    /// The pieces of the split image <paramref name="path"/> is the first piece of, in order, or
    /// just the path itself when it is an ordinary file. A piece other than the first is
    /// refused, and so is a set whose sizes do not add up.
    /// </summary>
    /// <exception cref="InvalidDataException">The set is not one a splitting tool would have written.</exception>
    public static IReadOnlyList<string> Discover(string path)
    {
        var full = Path.GetFullPath(path);
        if (PieceNumber(full) is not { } number)
        {
            return [full];
        }
        var digits = Path.GetExtension(full).Length - 1;
        string Piece(int n) => Path.ChangeExtension(full, "." + n.ToString("D" + digits, CultureInfo.InvariantCulture));

        if (number > 0 && File.Exists(Piece(number - 1)))
        {
            throw new InvalidDataException(
                $"{Path.GetFileName(full)} is a later piece of a split image. Choose the first piece, {Path.GetFileName(File.Exists(Piece(0)) ? Piece(0) : Piece(1))}.");
        }
        if (number > 1 || !File.Exists(Piece(number + 1)))
        {
            return [full];
        }

        var found = new List<string> { full };
        for (int n = number + 1; File.Exists(Piece(n)); n++)
        {
            found.Add(Piece(n));
        }

        // Every piece but the last is the size the splitting tool was asked for. Anything else
        // is a set with a damaged or foreign piece, or files that only look like a set.
        var size = new FileInfo(full).Length;
        for (int i = 1; i < found.Count; i++)
        {
            var length = new FileInfo(found[i]).Length;
            var last = i == found.Count - 1;
            if (last ? length > size : length != size)
            {
                throw new InvalidDataException(
                    $"{Path.GetFileName(full)} looks like a split image of {found.Count} pieces, but {Path.GetFileName(found[i])} is {length:N0} bytes " +
                    $"where {(last ? "at most " : "")}{size:N0} were expected. A piece is damaged or does not belong to the set.");
            }
        }
        return found;
    }

    /// <summary>The number in a <c>.001</c> style extension of three or more digits, or null.</summary>
    private static int? PieceNumber(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Length is >= 4 and <= 6 && ext.AsSpan(1).IndexOfAnyExceptInRange('0', '9') < 0
            ? int.Parse(ext.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture)
            : null;
    }

    public static SplitRawStream Open(IReadOnlyList<string> pieces)
    {
        var parts = new List<FileStream>(pieces.Count);
        try
        {
            foreach (var p in pieces)
            {
                parts.Add(new FileStream(p, FileMode.Open, FileAccess.Read, FileShare.Read));
            }
            return new SplitRawStream(parts);
        }
        catch
        {
            parts.ForEach(p => p.Dispose());
            throw;
        }
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _starts[^1];

    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_position >= Length || buffer.Length == 0)
        {
            return 0;
        }
        var i = Array.BinarySearch(_starts, _position);
        i = i >= 0 ? i : ~i - 1;
        while (_starts[i + 1] <= _position)
        {
            i++;   // an empty piece starts where the next one does
        }
        var want = (int)Math.Min(buffer.Length, _starts[i + 1] - _position);
        _parts[i].Position = _position - _starts[i];
        var n = _parts[i].Read(buffer[..want]);
        if (n == 0)
        {
            throw new EndOfStreamException($"{_parts[i].Name} became shorter while it was being read.");
        }
        _position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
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
            _parts.ForEach(p => p.Dispose());
        }
        base.Dispose(disposing);
    }
}
