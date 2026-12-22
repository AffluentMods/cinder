using System.IO.Compression;
using Cinder.Imaging.Aff4;
using Cinder.Imaging.Ewf;

namespace Cinder.Imaging;

/// <summary>
/// A format writer. Everything is written to <see cref="PartialPaths"/>; <see cref="Finish"/>
/// completes the image, stores it on the medium and moves it to <see cref="Paths"/>. Disposing
/// without finishing leaves only the partial files.
/// </summary>
internal abstract class ImageSink : IDisposable
{
    protected const int SectorSize = 512;
    protected const int BufferSize = 1 << 20;

    /// <summary>The files of the finished image.</summary>
    public abstract IReadOnlyList<string> Paths { get; }

    /// <summary>Where the data is until <see cref="Finish"/> succeeds.</summary>
    public abstract IReadOnlyList<string> PartialPaths { get; }

    /// <summary>The media must be a whole multiple of this many bytes (1 = any length).</summary>
    public virtual int SectorGranularity => 1;

    /// <summary>Bad sectors the container format had no way to record.</summary>
    public virtual long BadSectorsNotRecorded => 0;

    /// <summary>Files of an overwritten image that were deleted because the new image did not reuse them.</summary>
    public virtual IReadOnlyList<string> RemovedStaleSegments => [];

    /// <summary>Segment size used, for a segmented format.</summary>
    public virtual long? SegmentBytes => null;

    public abstract void Write(ReadOnlySpan<byte> data);

    /// <param name="digests">Digests of everything written.</param>
    /// <param name="unreadable">Ranges that hold filler, in order, for a format that can record them.</param>
    public abstract void Finish(Digests digests, IReadOnlyList<UnreadableRange> unreadable);

    /// <summary>
    /// Closes what was written so that it can be opened and read, under its partial name and
    /// without digests. For a job that failed part way.
    /// </summary>
    public abstract void FinishIncomplete(IReadOnlyList<UnreadableRange> unreadable);

    public abstract void Dispose();

    /// <summary>Removes whatever an unfinished run left behind. Call after <see cref="Dispose"/>.</summary>
    public void DeletePartial()
    {
        foreach (var p in PartialPaths)
        {
            try { File.Delete(p); } catch { /* best effort; the name still says partial */ }
        }
    }

    public static ImageSink Open(ImageJob job, long? sourceLength, BlockDevice? device) => job.Format switch
    {
        ImageFormat.Ewf => new EwfSink(job, sourceLength, device),
        ImageFormat.Aff4 => new Aff4Sink(job),
        ImageFormat.Vhd or ImageFormat.Vhdx => new VirtualDiskSink(job, sourceLength),
        _ => new RawSink(job.OutputPath, job.Overwrite, resume: false),
    };
}

/// <summary>
/// VHD / VHDX through DiscUtils' managed writers. Dynamic disks, so unallocated zero
/// runs cost nothing on disk. Both formats need the capacity up front, which is why a
/// source of unknown length cannot go to these formats: image it raw or E01 first.
/// </summary>
internal sealed class VirtualDiskSink : ImageSink
{
    private const long GiB = 1L << 30;

    private readonly FileStream _file;
    private readonly DiscUtils.VirtualDisk _disk;
    private readonly Stream _content;
    private readonly string _path;
    private readonly bool _overwrite;

    public VirtualDiskSink(ImageJob job, long? sourceLength)
    {
        if (sourceLength is not { } capacity || capacity <= 0)
        {
            throw new NotSupportedException($"{job.Format} needs the source size up front; this source does not report one. Image it raw or E01.");
        }
        // The limits Microsoft documents. A larger file can be written, but Windows refuses to
        // attach it, and that would only come out when somebody needs the image.
        var limit = job.Format == ImageFormat.Vhd ? 2040 * GiB : 64 * 1024 * GiB;
        if (capacity > limit)
        {
            throw new NotSupportedException(
                $"{job.Format} holds at most {limit / GiB:N0} GiB and the source has {capacity / GiB:N0} GiB. Nothing was written. " +
                (job.Format == ImageFormat.Vhd ? "Use VHDX, raw, E01 or AFF4." : "Use raw, E01 or AFF4."));
        }
        // Both formats are sector-granular; round a ragged tail up so the last bytes fit.
        capacity = (capacity + SectorSize - 1) / SectorSize * SectorSize;

        _path = job.OutputPath;
        _overwrite = job.Overwrite;
        _file = new FileStream(_path + InProcessImager.PartialSuffix, _overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, BufferSize);
        try
        {
            _disk = job.Format == ImageFormat.Vhd
                ? DiscUtils.Vhd.Disk.InitializeDynamic(_file, DiscUtils.Streams.Ownership.None, capacity)
                : DiscUtils.Vhdx.Disk.InitializeDynamic(_file, DiscUtils.Streams.Ownership.None, capacity);
            _content = _disk.Content;
            _content.Position = 0;
        }
        catch
        {
            _file.Dispose();
            DeletePartial();
            throw;
        }
    }

    public override IReadOnlyList<string> Paths => [_path];
    public override IReadOnlyList<string> PartialPaths => [_path + InProcessImager.PartialSuffix];
    public override int SectorGranularity => SectorSize;

    public override void Write(ReadOnlySpan<byte> data) => _content.Write(data);

    public override void Finish(Digests digests, IReadOnlyList<UnreadableRange> unreadable)
    {
        FinishIncomplete(unreadable);
        File.Move(_path + InProcessImager.PartialSuffix, _path, overwrite: _overwrite);
    }

    public override void FinishIncomplete(IReadOnlyList<UnreadableRange> unreadable)
    {
        // DiscUtils' VHDX content stream does not implement Flush; disposing the disk
        // writes the block allocation table and metadata for both formats.
        _disk.Dispose();
        Durable.FlushToDisk(_file);
        _file.Dispose();
    }

    public override void Dispose()
    {
        try { _disk.Dispose(); } catch { }
        _file.Dispose();
    }
}

internal sealed class Aff4Sink : ImageSink
{
    private readonly Aff4Writer _writer;
    private readonly string _path;
    private readonly bool _overwrite;

    public Aff4Sink(ImageJob job)
    {
        _path = Path.GetFullPath(job.OutputPath);
        _overwrite = job.Overwrite;
        _writer = new Aff4Writer(_path + InProcessImager.PartialSuffix, new Aff4Writer.Options
        {
            Overwrite = _overwrite,
            Compress = job.CompressionLevel > 0,
            CaseNumber = job.CaseNumber,
            EvidenceNumber = job.EvidenceNumber,
            Examiner = job.ExaminerName,
            Description = job.Description,
            Notes = job.Notes,
            Source = job.SourceDevice,
        });
    }

    public override IReadOnlyList<string> Paths => [_path];
    public override IReadOnlyList<string> PartialPaths => [_path + InProcessImager.PartialSuffix];

    public override void Write(ReadOnlySpan<byte> data) => _writer.Write(data);

    public override void Finish(Digests digests, IReadOnlyList<UnreadableRange> unreadable)
    {
        _writer.Finish(digests.Md5, digests.Sha1, digests.Sha256);
        File.Move(_path + InProcessImager.PartialSuffix, _path, overwrite: _overwrite);
    }

    public override void FinishIncomplete(IReadOnlyList<UnreadableRange> unreadable) => _writer.FinishIncomplete();
    public override void Dispose() => _writer.Dispose();
}

/// <summary>A flat image. The only format that can be written out of order, and so the only one that can be resumed.</summary>
internal sealed class RawSink : ImageSink
{
    private readonly FileStream _out;
    private readonly string _path;
    private readonly bool _overwrite;

    public RawSink(string path, bool overwrite, bool resume)
    {
        _path = path;
        _overwrite = overwrite;
        var mode = resume ? FileMode.Open : overwrite ? FileMode.Create : FileMode.CreateNew;
        // Written in large blocks, so a buffer would only add a copy.
        _out = new FileStream(path + InProcessImager.PartialSuffix, mode, FileAccess.ReadWrite, FileShare.Read, bufferSize: 0);
    }

    public override IReadOnlyList<string> Paths => [_path];
    public override IReadOnlyList<string> PartialPaths => [_path + InProcessImager.PartialSuffix];

    public long Length { get => _out.Length; set => _out.SetLength(value); }

    public override void Write(ReadOnlySpan<byte> data) => _out.Write(data);
    public void WriteAt(long offset, ReadOnlySpan<byte> data) => RandomAccess.Write(_out.SafeFileHandle, data, offset);
    public int ReadAt(long offset, Span<byte> data) => RandomAccess.Read(_out.SafeFileHandle, data, offset);

    /// <summary>Stores everything written so far on the medium.</summary>
    public void Checkpoint() => Durable.FlushToDisk(_out);

    public override void Finish(Digests digests, IReadOnlyList<UnreadableRange> unreadable)
    {
        FinishIncomplete(unreadable);
        File.Move(_path + InProcessImager.PartialSuffix, _path, overwrite: _overwrite);
    }

    public override void FinishIncomplete(IReadOnlyList<UnreadableRange> unreadable)
    {
        Checkpoint();
        _out.Dispose();
    }

    public override void Dispose() => _out.Dispose();
}

internal sealed class EwfSink : ImageSink
{
    private readonly EwfWriter _writer;

    public EwfSink(ImageJob job, long? sourceLength, BlockDevice? device)
    {
        var segment = EwfWriter.ChooseSegmentBytes(sourceLength, Math.Clamp(job.SegmentSizeMiB, 4, 2000) * 1024L * 1024);
        SegmentBytes = segment;
        _writer = new EwfWriter(job.OutputPath, new EwfWriter.Options
        {
            MaxSegmentBytes = segment,
            ExpectedMediaBytes = sourceLength,
            Compress = job.CompressionLevel > 0,
            Compression = job.CompressionLevel >= 2 ? CompressionLevel.SmallestSize : CompressionLevel.Optimal,
            CaseNumber = job.CaseNumber,
            EvidenceNumber = job.EvidenceNumber,
            Examiner = job.ExaminerName,
            Description = job.Description,
            Notes = job.Notes,
            DeviceModel = device?.Model,
            DeviceSerial = device?.Serial,
            MediaType = device?.Removable == true ? (byte)0x00 : (byte)0x01,
            MediaFlags = InProcessImager.IsDevicePath(job.SourceDevice) ? (byte)0x02 : (byte)0x01,
            AcquisitionTool = "Cinder " + (typeof(InProcessImager).Assembly.GetName().Version?.ToString(3) ?? ""),
            PartialSuffix = InProcessImager.PartialSuffix,
            Overwrite = job.Overwrite,
        });
    }

    public override IReadOnlyList<string> Paths => _writer.SegmentPaths;
    public override IReadOnlyList<string> PartialPaths => _writer.WorkingPaths;
    public override int SectorGranularity => SectorSize;
    public override long BadSectorsNotRecorded => _writer.BadSectorsNotRecorded;
    public override IReadOnlyList<string> RemovedStaleSegments => _writer.RemovedStaleSegments;
    public override long? SegmentBytes { get; }

    public override void Write(ReadOnlySpan<byte> data) => _writer.Write(data);

    public override void Finish(Digests digests, IReadOnlyList<UnreadableRange> unreadable)
    {
        Note(unreadable);
        _writer.Finish(digests.Md5, digests.Sha1);
    }

    public override void FinishIncomplete(IReadOnlyList<UnreadableRange> unreadable)
    {
        Note(unreadable);
        _writer.FinishIncomplete();
    }

    private void Note(IReadOnlyList<UnreadableRange> unreadable)
    {
        foreach (var (offset, length) in unreadable)
        {
            var first = offset / SectorSize;
            _writer.AddBadSectors(first, (offset + length + SectorSize - 1) / SectorSize - first);
        }
    }

    public override void Dispose() => _writer.Dispose();
}
