namespace Cinder.Carving;

/// <summary>
/// Carves only the given regions of an image, such as the free space of its volumes, with the
/// standard <see cref="FileCarver"/>. An object that runs past the end of its region is reported
/// as cut off, because what follows belongs to another file.
/// </summary>
public sealed record CarveRegion(string Source, long Offset, long Length);

public sealed class SlackUnallocCarver(FileCarver carver)
{
    private readonly FileCarver _carver = carver ?? throw new ArgumentNullException(nameof(carver));

    public async IAsyncEnumerable<CarveHit> CarveRegionsAsync(
        Stream image,
        IEnumerable<CarveRegion> regions,
        string? outputDirectory = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(regions);

        foreach (var region in regions)
        {
            ct.ThrowIfCancellationRequested();

            // Region lists come from a parser reading the evidence; a region that is not
            // inside the image is skipped rather than allowed to throw out of the whole carve.
            if (region.Offset < 0 || region.Length <= 0 || (image.CanSeek && region.Offset >= image.Length))
            {
                continue;
            }
            var length = image.CanSeek ? Math.Min(region.Length, image.Length - region.Offset) : region.Length;

            image.Position = region.Offset;
            var slice = new SubStream(image, length);

            // The region's offset is handed to the carver, which uses it for the reported
            // offsets and for the output file names. Naming files by the slice-relative
            // offset, as before, made every region's object at relative offset N overwrite
            // the previous region's — with both hits left pointing at the survivor.
            await foreach (var hit in _carver.CarveAsync(slice, region.Offset, outputDirectory, null, ct).ConfigureAwait(false))
            {
                yield return hit;
            }
        }
    }

    /// <summary>
    /// Stream wrapper that exposes a fixed slice of an underlying stream.
    ///
    /// <para>Seekable whenever the underlying image is. That matters: the carver falls back to
    /// window-bounded extraction on a non-seekable source, so a slice that refused to seek
    /// capped every carved object at the current 4 MiB window. Positions are slice-relative
    /// and every read re-seats the underlying stream, so interleaved use is safe.</para>
    /// </summary>
    private sealed class SubStream(Stream inner, long length) : Stream
    {
        private readonly Stream _inner = inner;
        private readonly long _start = inner.Position;
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => length;

        public override long Position
        {
            get => _read;
            set
            {
                if (!CanSeek)
                {
                    throw new NotSupportedException();
                }
                if (value < 0 || value > length)
                {
                    throw new ArgumentOutOfRangeException(nameof(value));
                }
                _read = value;
            }
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _read + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return _read;
        }

        public override int Read(byte[] buffer, int offset, int count)
            => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var remaining = length - _read;
            if (remaining <= 0)
            {
                return 0;
            }
            if (_inner.CanSeek)
            {
                _inner.Position = _start + _read;
            }
            var n = _inner.Read(buffer[..(int)Math.Min(buffer.Length, remaining)]);
            _read += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var remaining = length - _read;
            if (remaining <= 0)
            {
                return 0;
            }
            if (_inner.CanSeek)
            {
                _inner.Position = _start + _read;
            }
            var n = await _inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, remaining)], ct).ConfigureAwait(false);
            _read += n;
            return n;
        }

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
