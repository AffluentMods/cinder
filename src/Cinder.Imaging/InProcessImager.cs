using System.Diagnostics;
using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Cinder.Imaging.Ewf;

namespace Cinder.Imaging;

/// <summary>
/// In-process acquisition: a source file, block device or existing container is read once,
/// hashed as it streams, and written either flat (<c>.dd</c>) or as an EnCase-layout EWF chain
/// (<c>.E01</c>, <c>.E02</c>, ...) through <see cref="EwfWriter"/>. Unreadable regions are
/// retried, then read in 4 KiB units and finally sector by sector so a single bad sector costs
/// one sector of zeros rather than a whole block, and every zero-filled sector is counted,
/// listed in the log written beside the image and, for EWF, recorded in the container's
/// <c>error2</c> section.
///
/// <para><b>Nothing unfinished sits at the output path.</b> Every format is written to
/// <c>&lt;output&gt;.partial</c> (each EWF segment to <c>&lt;segment&gt;.partial</c>), stored on
/// the medium, and renamed only when the image is complete. A cancelled job deletes its partial
/// files unless <see cref="ImageJob.KeepPartialOnStop"/> is set. A job that fails keeps them:
/// what was recovered from a dying disk is still worth having. They stay under the
/// <c>.partial</c> name, closed so that they can be opened, with a log that says the image is
/// incomplete and why.</para>
///
/// <para><b>A source that stops answering ends the job.</b> Zero-filling is for bad sectors, not
/// for a disk that has dropped off the bus: after <see cref="MaxConsecutiveFailedBlocks"/>
/// blocks in a row without one readable sector the acquisition is aborted with
/// <see cref="AcquisitionAbortedException"/>, and so is one whose source ends before the size it
/// reported. No sector past the source's known length is ever zero-filled.</para>
///
/// <para><b>An unfinished raw image can be continued.</b> A map beside it
/// (<c>&lt;output&gt;.map</c>, see <see cref="AcquisitionMap"/>) says what was read, and a job
/// with <see cref="ImageJob.Resume"/> reads the rest and tries the bad areas again.</para>
///
/// <para><b>Sector-granular formats.</b> EWF, VHD and VHDX store whole 512-byte sectors. When
/// the source does not end on a sector boundary the image is padded with zeros and the padding
/// is hashed, so the recorded digests are those of the stored media and any verifier (Cinder's,
/// ewfverify, FTK Imager) reproduces them. The log records the logical source length, the
/// padding, and the digests of the unpadded source.</para>
///
/// <para>Companions: <c>&lt;image&gt;.sha256</c> in <c>sha256sum</c> format for raw output
/// (the Verify tool reads it; EWF carries its digests inside), and <c>&lt;image&gt;.log.json</c>
/// with the job metadata: source, size, digests, bad sectors with offsets, examiner,
/// start/end times, segment list.</para>
/// </summary>
public sealed class InProcessImager : IDiskImager
{
    private const int BlockSize = 1 << 20;
    private const int SectorSize = 512;

    /// <summary>
    /// First step down from a failed block. 4 KiB is the logical sector size of 4Kn drives, on
    /// which a 512-byte read is refused outright, and a whole number of sectors on every other
    /// drive, so this size is readable wherever the medium is, whatever the sector size.
    /// </summary>
    private const int CoarseUnit = 4096;

    /// <summary>Bad sectors listed one by one in the log. The list of ranges beside it is always complete.</summary>
    private const int MaxLoggedBadSectors = 10_000;

    /// <summary>Suffix carried by every output file until the image is complete.</summary>
    public const string PartialSuffix = ".partial";

    /// <summary>Suffix of the map that lets an unfinished raw image be continued.</summary>
    public const string MapSuffix = ".map";

    private const string LogSuffix = ".log.json";

    private static readonly JsonSerializerOptions LogJson = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,   // a file, not a web page: keep names readable
    };

    /// <summary>
    /// Consecutive 1 MiB blocks without a single readable sector after which the source is
    /// taken to have failed or been disconnected, and the acquisition is aborted rather than
    /// zero-filled to the end. 64 leaves room for a 64 MiB dead region on a damaged disk.
    /// <see cref="ImageJob.AbortAfterUnreadableMiB"/> sets it for one job.
    /// </summary>
    public int MaxConsecutiveFailedBlocks { get; init; } = 64;

    /// <summary>How often the map of a raw image is stored, after the data it describes.</summary>
    internal TimeSpan CheckpointInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Which disks the source and the output are on.</summary>
    internal IDiskLayout Layout { get; init; } = BlockDevices.Layout;

    /// <summary>What the system knows about a source device.</summary>
    internal Func<string, BlockDevice?> Describe { get; init; } = BlockDevices.Describe;

    public static bool Supports(ImageFormat format) =>
        format is ImageFormat.Raw or ImageFormat.Ewf or ImageFormat.Vhd or ImageFormat.Vhdx or ImageFormat.Aff4;

    public async Task<ImageJobResult> ImageAsync(ImageJob job, IProgress<ImageJobProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        // Everything that can refuse the job does so before the source is touched.
        Validate(job);
        OutputGuard.Check(job, Layout);

        await using var source = OpenSource(job.SourceDevice);
        return await ImageStreamAsync(source, job, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Images an already-open source. Public so the retry / sector-fallback logic can be
    /// exercised against a stream that fails on demand, which a real disk will not do to order.
    /// </summary>
    public async Task<ImageJobResult> ImageStreamAsync(Stream source, ImageJob job, IProgress<ImageJobProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(job);
        Validate(job);

        var placeNote = OutputGuard.Check(job, Layout);
        if (!job.Resume)
        {
            RefuseIfExists(job);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(job.OutputPath))!);
        var device = IsDevicePath(job.SourceDevice) ? Describe(job.SourceDevice) : null;

        using var run = new Acquisition(this, source, job, device, placeNote, progress, ct);
        var result = await run.RunAsync().ConfigureAwait(false);
        if (job.VerifyAfter)
        {
            var check = await OutputVerifier.CheckAsync(job.OutputPath, job.Format, result, progress, ct).ConfigureAwait(false);
            result = result with { OutputCheck = check };
            run.LogCheck(check);
        }
        progress?.Report(new ImageJobProgress(result.BytesWritten, result.SourceLength, result.BytesWritten / Math.Max(0.001, result.Elapsed.TotalSeconds), result.BadSectors, "done"));
        return result;
    }

    private void Validate(ImageJob job)
    {
        if (!Supports(job.Format))
        {
            throw new NotSupportedException($"InProcessImager writes raw, EWF, AFF4, VHD and VHDX images; {job.Format} is not supported in-process.");
        }
        if (MaxConsecutiveFailedBlocks < 1)
        {
            throw new InvalidOperationException($"{nameof(MaxConsecutiveFailedBlocks)} must be at least 1.");
        }
        if (job.AbortAfterUnreadableMiB is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(job), "The number of unreadable megabytes to stop after cannot be negative. 0 means never stop.");
        }
        if (job.Resume && job.Format != ImageFormat.Raw)
        {
            throw new NotSupportedException("Only a raw image can be continued. An unfinished E01, AFF4, VHD or VHDX has to be started again.");
        }
        if (job.Format == ImageFormat.Ewf && !EwfWriter.IsFirstSegmentName(job.OutputPath))
        {
            throw new ArgumentException(
                $"'{Path.GetFileName(job.OutputPath)}' is not a usable name for an E01 image. The name must end in .E01: the later segments are named from it.", nameof(job));
        }
    }

    /// <summary>True when an unfinished raw image and its map are at this output path.</summary>
    public static bool CanResume(string outputPath) =>
        !string.IsNullOrWhiteSpace(outputPath) && File.Exists(outputPath + PartialSuffix) && File.Exists(outputPath + MapSuffix);

    /// <summary>The files that belong to an image at this path without being part of it.</summary>
    internal static IEnumerable<string> CompanionsOf(string output) =>
        new[] { ".sha256", ".sha1", ".md5", LogSuffix, PartialSuffix + LogSuffix, MapSuffix }.Select(s => output + s);

    /// <summary>
    /// Refuses to start when the image, or the working file of an earlier run, is already
    /// there and the job did not ask for it to be replaced. Called before anything is created.
    /// </summary>
    private static void RefuseIfExists(ImageJob job)
    {
        if (job.Overwrite)
        {
            return;
        }
        var output = job.OutputPath;
        var existing = job.Format == ImageFormat.Ewf
            ? EwfWriter.ExistingChain(output, PartialSuffix)
            : [.. new[] { output, output + PartialSuffix }.Where(File.Exists)];
        if (existing.Count > 0)
        {
            var what = existing[0].EndsWith(PartialSuffix, StringComparison.Ordinal) && existing.Count == 1
                ? $"{existing[0]} already exists: the unfinished image of an earlier run"
                : $"{existing[0]} already exists";
            throw new OutputExistsException(
                $"{what}. Nothing was written. Choose another output, move the existing file away, or set {nameof(ImageJob)}.{nameof(ImageJob.Overwrite)}.",
                existing);
        }
        // A log or a digest without its image still documents an acquisition.
        var records = CompanionsOf(output).Where(File.Exists).ToList();
        if (records.Count > 0)
        {
            throw new OutputExistsException(
                $"{records[0]} already exists: the record of an earlier acquisition with this name. Nothing was written. " +
                $"Choose another output, move the existing file away, or set {nameof(ImageJob)}.{nameof(ImageJob.Overwrite)}.",
                records);
        }
    }

    // ---- one acquisition ----------------------------------------------------------------------

    /// <summary>The state of one job, so that the log can be written from wherever it ends.</summary>
    private sealed class Acquisition : IDisposable
    {
        private readonly InProcessImager _owner;
        private readonly Stream _source;
        private readonly ImageJob _job;
        private readonly BlockDevice? _device;
        private readonly string? _placeNote;
        private readonly IProgress<ImageJobProgress>? _progress;
        private readonly CancellationToken _ct;

        private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly Stopwatch _sinceCheckpoint = Stopwatch.StartNew();
        private readonly long? _total;
        private readonly DigestSet _digests;
        private readonly List<UnreadableRange> _bad = [];
        private readonly JsonArray _earlierAttempts = [];

        private ImageSink _sink = null!;
        private AcquisitionMap? _map;
        private long _written;
        private long _bytesThisRun;
        private int _padding;
        private Digests _final = new(null, null, null);
        private Digests? _logical;
        private JsonObject? _log;
        private bool _finishing;

        /// <summary>Blocks in a row without a readable sector, and where the first of them starts.</summary>
        private int _failedRun;
        private long _failedFrom;

        public Acquisition(InProcessImager owner, Stream source, ImageJob job, BlockDevice? device, string? placeNote,
            IProgress<ImageJobProgress>? progress, CancellationToken ct)
        {
            _owner = owner;
            _source = source;
            _job = job;
            _device = device;
            _placeNote = placeNote;
            _progress = progress;
            _ct = ct;
            _total = TryLength(source);
            // EWF and AFF4 record digests in the container; make sure they exist for those formats.
            _digests = new DigestSet(job.ComputeMd5 || IsContainer, job.ComputeSha1 || IsContainer, job.ComputeSha256);
        }

        private bool IsContainer => _job.Format is ImageFormat.Ewf or ImageFormat.Aff4;
        private string MapPath => _job.OutputPath + MapSuffix;
        private long BadSectors => _bad.Sum(r => (r.Length + SectorSize - 1) / SectorSize);

        public async Task<ImageJobResult> RunAsync()
        {
            if (_job.Resume)
            {
                await OpenEarlierAsync().ConfigureAwait(false);
            }
            else
            {
                _sink = ImageSink.Open(_job, _total, _device);
            }

            try
            {
                if (_job.Resume)
                {
                    await FillAsync().ConfigureAwait(false);
                }
                else
                {
                    if (_job.Format == ImageFormat.Raw && _total is { } size)
                    {
                        _map = new AcquisitionMap(size);
                        AddFacts(_map);
                        _map.Save(MapPath);   // from here on a crash leaves something that can be continued
                    }
                    await CopyAsync().ConfigureAwait(false);
                    await PadAsync().ConfigureAwait(false);
                }
                _ct.ThrowIfCancellationRequested();
                _final = _digests.Current();
                _finishing = true;
                _sink.Finish(_final, Filler());
            }
            catch (OperationCanceledException) when (_ct.IsCancellationRequested)
            {
                // What an earlier run recovered is never deleted by stopping this one.
                if (_job.KeepPartialOnStop || _job.Resume)
                {
                    Keep("Stopped by the examiner before the image was complete.");
                }
                else
                {
                    _sink.Dispose();
                    _sink.DeletePartial();
                    TryDelete(MapPath);
                }
                throw;
            }
            catch (Exception ex)
            {
                Keep(ex.Message);
                throw;
            }
            finally
            {
                _sink.Dispose();
            }

            // The image is finished and in place by now, so its companions are written
            // regardless of a late cancellation. Those of an image it replaced go first: an old
            // digest beside a new image would fail every later verification.
            foreach (var stale in CompanionsOf(_job.OutputPath))
            {
                TryDelete(stale);
            }
            if (_final.Sha256Hex is { } sha256 && !IsContainer)
            {
                Durable.WriteText(_job.OutputPath + ".sha256", $"{sha256}  {Path.GetFileName(_job.OutputPath)}\n");
            }
            _log = BuildLog(complete: true, error: null);
            WriteLog(_job.OutputPath + LogSuffix, _log);

            return new ImageJobResult(_job.OutputPath, _written, _final.Md5Hex, _final.Sha1Hex, _final.Sha256Hex, null, BadSectors, _clock.Elapsed,
                SourceDamagedChunks: SourceDamage(), PaddingBytes: _padding, SourceLength: _total, BadRanges: [.. _bad],
                SourceUnreadableRanges: SourceUnreadable(), OutputCheck: new OutputCheck(OutputCheckStatus.NotRequested), OutputPlaceNote: _placeNote);
        }

        /// <summary>Adds what the read-back showed to the log of the finished image.</summary>
        public void LogCheck(OutputCheck check)
        {
            _log!["verification"] = new JsonObject
            {
                ["status"] = check.Status.ToString().ToLowerInvariant(),
                ["detail"] = check.Detail,
                ["damaged_chunks"] = check.DamagedChunks,
                ["finished_utc"] = Now(),
            };
            WriteLog(_job.OutputPath + LogSuffix, _log);
        }

        // ---- copying from the start -----------------------------------------------------------

        /// <summary>
        /// Reads the source once from start to end. While one block is hashed and written the
        /// next one is read, so the slowest of the three sets the pace. The two never touch the
        /// same buffer, and a failed write surfaces here, never as a read error.
        /// </summary>
        private async Task CopyAsync()
        {
            var buffers = new[] { new byte[BlockSize], new byte[BlockSize] };
            var pending = Task.CompletedTask;
            var pendingBytes = 0;

            async Task SettleAsync()
            {
                var task = pending;
                var n = pendingBytes;
                (pending, pendingBytes) = (Task.CompletedTask, 0);
                await task.ConfigureAwait(false);
                if (n > 0)
                {
                    _written += n;
                    _bytesThisRun += n;
                    Report(_written, "reading");
                }
            }

            try
            {
                long position = 0;
                for (int i = 0; ; i ^= 1)
                {
                    _ct.ThrowIfCancellationRequested();
                    var buffer = buffers[i];
                    var read = await ReadBlockAsync(position, buffer, probePastEnd: true).ConfigureAwait(false);
                    await SettleAsync().ConfigureAwait(false);
                    if (read.Bytes <= 0)
                    {
                        break;
                    }

                    if (_owner.CheckpointInterval <= _sinceCheckpoint.Elapsed)
                    {
                        Checkpoint();
                    }
                    Note(position, read);
                    var data = buffer.AsMemory(0, read.Bytes);
                    pendingBytes = read.Bytes;
                    pending = Task.WhenAll(_digests.AppendAsync(data), Task.Run(() => _sink.Write(data.Span), CancellationToken.None));
                    position += read.Bytes;

                    if (LimitReached(read, position - read.Bytes))
                    {
                        await SettleAsync().ConfigureAwait(false);
                        throw SourceGone(position);
                    }
                }
                if (_total is { } total && position < total)
                {
                    throw EndedEarly(position, total);
                }
            }
            catch
            {
                // The block in flight must land before anything is closed under it.
                try { await SettleAsync().ConfigureAwait(false); } catch { /* the first failure is the one to report */ }
                throw;
            }
        }

        /// <summary>
        /// Sector-granular formats store whole sectors. Pad here, and hash the padding, so the
        /// digests describe the media the container actually holds.
        /// </summary>
        private async Task PadAsync()
        {
            _padding = (int)((_sink.SectorGranularity - (_written % _sink.SectorGranularity)) % _sink.SectorGranularity);
            if (_padding > 0)
            {
                _logical = _digests.Current();
                var zeros = new byte[_padding];
                await _digests.AppendAsync(zeros).ConfigureAwait(false);
                _sink.Write(zeros);
            }
        }

        // ---- continuing an earlier run --------------------------------------------------------

        private RawSink Raw => (RawSink)_sink;

        private async Task OpenEarlierAsync()
        {
            if (!CanResume(_job.OutputPath))
            {
                throw new CannotResumeException(
                    $"There is no unfinished image to continue at {_job.OutputPath}: both {Path.GetFileName(_job.OutputPath)}{PartialSuffix} and " +
                    $"{Path.GetFileName(_job.OutputPath)}{MapSuffix} are needed. Nothing was changed.");
            }
            if (File.Exists(_job.OutputPath) && !_job.Overwrite)
            {
                throw new OutputExistsException($"{_job.OutputPath} already exists. Nothing was written.", [_job.OutputPath]);
            }
            AcquisitionMap map;
            try
            {
                map = AcquisitionMap.Load(MapPath);
            }
            catch (InvalidDataException ex)
            {
                throw new CannotResumeException(ex.Message + " Nothing was changed.");
            }
            if (_total is not { } total)
            {
                throw new CannotResumeException("The source does not report its size, so it cannot be shown to be the one the unfinished image was made from. Nothing was changed.");
            }
            if (map.Size != total)
            {
                throw new CannotResumeException($"The unfinished image is of a source of {map.Size:N0} bytes and this one has {total:N0}. It is not the same source. Nothing was changed.");
            }
            if (map.Runs().Any(r => r.Offset % SectorSize != 0))
            {
                throw new CannotResumeException("The map has areas that do not start on a sector. Nothing was changed.");
            }
            foreach (var (fact, now) in Facts())
            {
                if (map.Facts.TryGetValue(fact, out var before) && before != now)
                {
                    throw new CannotResumeException($"The unfinished image is of the disk with {fact} \"{before}\" and this one has \"{now}\". Nothing was changed.");
                }
            }

            var sink = new RawSink(_job.OutputPath, _job.Overwrite, resume: true);
            try
            {
                // A crash can lose the end of the file while the map already lists it.
                if (sink.Length < total)
                {
                    map.Set(sink.Length / SectorSize * SectorSize, total, AcquisitionMap.Untried);
                }
                await CompareWithSourceAsync(map, sink).ConfigureAwait(false);
            }
            catch
            {
                sink.Dispose();
                throw;
            }
            AddFacts(map);
            LoadEarlierLog();
            _sink = sink;
            _map = map;
        }

        /// <summary>
        /// Reads a piece at both ends of what was acquired again and compares it. Sizes repeat
        /// between disks and a USB bridge can hide the serial, so this is what ties the two together.
        /// </summary>
        private async Task CompareWithSourceAsync(AcquisitionMap map, RawSink sink)
        {
            var done = map.Ranges(AcquisitionMap.Done);
            if (done.Count == 0)
            {
                return;
            }
            var last = done[^1];
            var tail = Math.Max(last.Offset, (last.Offset + last.Length - 1) / CoarseUnit * CoarseUnit - BlockSize + CoarseUnit);
            var compared = false;
            foreach (var (offset, length) in new[] { (done[0].Offset, done[0].Length), (tail, last.Offset + last.Length - tail) })
            {
                var now = new byte[(int)Math.Min(BlockSize, length)];
                int n;
                try
                {
                    Seek(offset);
                    n = await ReadFullAsync(now).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsReadError(ex))
                {
                    continue;   // it was readable once; the disk may be getting worse
                }
                var before = new byte[now.Length];
                sink.ReadAt(offset, before);
                if (n != now.Length || !before.AsSpan().SequenceEqual(now))
                {
                    throw new CannotResumeException($"The source does not hold what the unfinished image has at offset {offset:N0}. It is another source, or it has changed. Nothing was changed.");
                }
                compared = true;
            }
            if (!compared)
            {
                throw new CannotResumeException("Nothing that was read before can be read now, so the source cannot be shown to be the same one. Nothing was changed.");
            }
        }

        /// <summary>Reads what is missing: first what was never tried, then what failed before.</summary>
        private async Task FillAsync()
        {
            var map = _map!;
            var total = _total!.Value;
            var buffer = new byte[BlockSize];
            RefreshFromMap();
            foreach (var status in new[] { AcquisitionMap.Untried, AcquisitionMap.Bad })
            {
                foreach (var (offset, length) in map.Ranges(status))
                {
                    var end = offset + length;
                    for (var position = offset; position < end;)
                    {
                        _ct.ThrowIfCancellationRequested();
                        var want = (int)Math.Min(BlockSize, end - position);
                        var read = await ReadBlockAsync(position, buffer.AsMemory(0, want), probePastEnd: false).ConfigureAwait(false);
                        if (read.Bytes > 0)
                        {
                            Raw.WriteAt(position, buffer.AsSpan(0, read.Bytes));
                            Note(position, read);
                            _bytesThisRun += read.Bytes;
                            RefreshFromMap();
                            Report(_written, "reading");
                        }
                        if (read.Bytes < want)
                        {
                            throw EndedEarly(position + read.Bytes, total);
                        }
                        // An area that is known to be bad says nothing about the source being gone.
                        if (status == AcquisitionMap.Untried && LimitReached(read, position))
                        {
                            throw SourceGone(position + read.Bytes);
                        }
                        position += read.Bytes;
                        if (_owner.CheckpointInterval <= _sinceCheckpoint.Elapsed)
                        {
                            Checkpoint();
                        }
                    }
                }
                _failedRun = 0;
            }
            if (Raw.Length != total)
            {
                Raw.Length = total;
            }

            // The digests are of the whole image, and only part of it passed through here.
            for (long at = 0; at < total;)
            {
                _ct.ThrowIfCancellationRequested();
                var n = Raw.ReadAt(at, buffer.AsSpan(0, (int)Math.Min(BlockSize, total - at)));
                if (n <= 0)
                {
                    throw new EndOfStreamException("The unfinished image became shorter while it was being read.");
                }
                await _digests.AppendAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                at += n;
                Report(at, "hashing");
            }
        }

        private void RefreshFromMap()
        {
            _bad.Clear();
            _bad.AddRange(_map!.Ranges(AcquisitionMap.Bad));
            _written = _map.Size - _map.Ranges(AcquisitionMap.Untried).Sum(r => r.Length);
        }

        // ---- bookkeeping ----------------------------------------------------------------------

        private void Note(long position, BlockRead read)
        {
            _map?.Set(position, read.Bytes, AcquisitionMap.Done);
            foreach (var range in read.Bad)
            {
                _map?.Set(range.Offset, range.Length, AcquisitionMap.Bad);
                Append(_bad, range);
            }
        }

        private bool LimitReached(BlockRead read, long position)
        {
            if (!read.EntirelyUnreadable)
            {
                _failedRun = 0;
                return false;
            }
            if (_failedRun++ == 0)
            {
                _failedFrom = position;
            }
            var limit = _job.AbortAfterUnreadableMiB ?? _owner.MaxConsecutiveFailedBlocks;
            if (limit == 0)
            {
                // Never stopping is only safe when the size of the source ends the job.
                limit = _total is null ? _owner.MaxConsecutiveFailedBlocks : int.MaxValue;
            }
            return _failedRun >= limit;
        }

        private AcquisitionAbortedException SourceGone(long position) => new(
            $"Acquisition aborted at offset {position:N0}: the last {_failedRun} blocks ({position - _failedFrom:N0} bytes) " +
            "had no readable sector, so the source has failed or been disconnected. " +
            $"The image is INCOMPLETE; what was read is in {string.Join(", ", _sink.PartialPaths)}.",
            _written, _sink.PartialPaths);

        private AcquisitionAbortedException EndedEarly(long position, long total) => new(
            $"Acquisition aborted: the source stopped returning data at offset {position:N0} although it reports {total:N0} bytes, " +
            $"so {total - position:N0} bytes are missing. It may have been disconnected. " +
            $"The image is INCOMPLETE; what was read is in {string.Join(", ", _sink.PartialPaths)}.",
            _written, _sink.PartialPaths);

        private void Checkpoint()
        {
            _sinceCheckpoint.Restart();
            if (_map is not null)
            {
                // The data first: a map must never list something that is not stored yet.
                Raw.Checkpoint();
                _map.Save(MapPath);
            }
        }

        /// <summary>
        /// Closes an image that will not be finished in this run so that it can be read, with
        /// its map and a log. Nothing in here may hide the failure that led to it.
        /// </summary>
        private void Keep(string error)
        {
            try { if (!_finishing) _sink.FinishIncomplete(Filler()); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { error += $" The partial image could not be closed properly either: {ex.Message}"; }
            _sink.Dispose();

            if (_map is not null)
            {
                if (_failedRun > 0)
                {
                    // Not proof of bad sectors: the disk had gone. Read these again first next time.
                    _map.Set(_failedFrom, (long)_failedRun * BlockSize, AcquisitionMap.Untried);
                }
                try { _map.Save(MapPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }

            // With Overwrite the image being replaced is still in place, and so is its log.
            var log = File.Exists(_job.OutputPath) ? _job.OutputPath + PartialSuffix + LogSuffix : _job.OutputPath + LogSuffix;
            try { WriteLog(log, BuildLog(complete: false, error)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private int SourceDamage() => (_source as IEvidenceDamageSource)?.DamagedChunks.Count ?? 0;
        private IReadOnlyList<UnreadableRange> SourceUnreadable() => (_source as IUnreadableRangeSource)?.UnreadableRanges ?? [];

        /// <summary>Every range of the image that holds filler: what this run could not read, and what the source image says it could not.</summary>
        private List<UnreadableRange> Filler()
        {
            var earlier = SourceUnreadable();
            if (earlier.Count == 0)
            {
                return _bad;
            }
            var end = _written + _padding;
            var all = new List<UnreadableRange>();
            foreach (var r in _bad.Concat(earlier).Where(r => r.Length > 0 && r.Offset < end).OrderBy(r => r.Offset))
            {
                Append(all, r with { Length = Math.Min(r.Length, end - r.Offset) });
            }
            return all;
        }

        /// <summary>Adds a range that starts at or after the last one, merging it when they touch.</summary>
        private static void Append(List<UnreadableRange> ranges, UnreadableRange next)
        {
            if (ranges.Count > 0 && ranges[^1] is var last && last.Offset + last.Length >= next.Offset)
            {
                ranges[^1] = last with { Length = Math.Max(last.Length, next.Offset + next.Length - last.Offset) };
            }
            else
            {
                ranges.Add(next);
            }
        }

        private IEnumerable<(string, string)> Facts()
        {
            if (_device?.Model is { } model) yield return ("model", model);
            if (_device?.Serial is { } serial) yield return ("serial", serial);
        }

        private void AddFacts(AcquisitionMap map)
        {
            map.Facts["source"] = _job.SourceDevice;
            foreach (var (fact, value) in Facts())
            {
                map.Facts[fact] = value;
            }
        }

        private void Report(long bytes, string phase) =>
            _progress?.Report(new ImageJobProgress(bytes, _total, _bytesThisRun / Math.Max(0.001, _clock.Elapsed.TotalSeconds), BadSectors, phase));

        // ---- the log --------------------------------------------------------------------------

        private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        private static void WriteLog(string path, JsonObject log) => Durable.WriteText(path, log.ToJsonString(LogJson));

        /// <summary>The logs of the runs that led up to this one stay on record inside the new log.</summary>
        private void LoadEarlierLog()
        {
            foreach (var path in new[] { _job.OutputPath + PartialSuffix + LogSuffix, _job.OutputPath + LogSuffix })
            {
                try
                {
                    if (JsonNode.Parse(File.ReadAllText(path)) is JsonObject log && log["complete"]?.GetValueKind() == JsonValueKind.False)
                    {
                        foreach (var older in (log["earlier_attempts"] as JsonArray ?? []).ToList())
                        {
                            _earlierAttempts.Add(older?.DeepClone());
                        }
                        log.Remove("earlier_attempts");
                        _earlierAttempts.Add(log);
                        return;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }

        private static JsonNode Ranges(IEnumerable<UnreadableRange> ranges) =>
            JsonSerializer.SerializeToNode(ranges.Select(r => new { offset = r.Offset, length = r.Length }))!;

        private IEnumerable<long> BadSectorOffsets()
        {
            foreach (var (offset, length) in _bad)
            {
                for (var at = offset; at < offset + length; at += SectorSize)
                {
                    yield return at;
                }
            }
        }

        private JsonObject BuildLog(bool complete, string? error)
        {
            var badSectors = BadSectors;
            return (JsonObject)JsonSerializer.SerializeToNode(new
            {
                tool = "Cinder InProcessImager",
                format = _job.Format.ToString(),
                source = _job.SourceDevice,
                source_device = _device is null ? null : new
                {
                    model = _device.Model,
                    serial = _device.Serial,
                    size_bytes = _device.SizeBytes,
                    logical_sector_size = _device.LogicalSectorSize,
                    physical_sector_size = _device.PhysicalSectorSize,
                    bus = _device.Bus,
                    removable = _device.Removable,
                    write_protected = _device.ReadOnly,
                },
                output = _job.OutputPath,
                output_device_check = !IsDevicePath(_job.SourceDevice) ? "not needed: the source is a file" : _placeNote ?? "the image is not on the disk being imaged",
                complete,
                status = complete ? "complete" : "incomplete",
                error,
                segments = complete ? _sink.Paths : [.. _sink.PartialPaths.Where(File.Exists)],
                segment_size_mib = _sink.SegmentBytes / (1024 * 1024),
                started_utc = _started.ToString("O", CultureInfo.InvariantCulture),
                finished_utc = Now(),
                elapsed_seconds = _clock.Elapsed.TotalSeconds,
                bytes_written = _written,
                logical_source_bytes = _written,
                padding_bytes = _padding,
                image_media_bytes = _written + _padding,
                source_length = _total,
                source_length_known = _total is not null,
                md5 = _final.Md5Hex,
                sha1 = _final.Sha1Hex,
                sha256 = _final.Sha256Hex,
                logical_md5 = (_logical ?? _final).Md5Hex,
                logical_sha1 = (_logical ?? _final).Sha1Hex,
                logical_sha256 = (_logical ?? _final).Sha256Hex,
                bad_sectors = badSectors,
                bad_ranges = Ranges(_bad),
                bad_sector_offsets = BadSectorOffsets().Take(MaxLoggedBadSectors),
                bad_sector_list_truncated = badSectors > MaxLoggedBadSectors,
                bad_sectors_not_recorded_in_container = _sink.BadSectorsNotRecorded,
                abort_after_unreadable_mib = _job.AbortAfterUnreadableMiB ?? _owner.MaxConsecutiveFailedBlocks,
                overwrite = _job.Overwrite,
                resumed = _job.Resume,
                earlier_attempts = _earlierAttempts.DeepClone(),
                removed_stale_segments = _sink.RemovedStaleSegments,
                source_damaged_chunks = SourceDamage(),
                source_unreadable_ranges = Ranges(SourceUnreadable()),
                examiner = _job.ExaminerName,
                case_number = _job.CaseNumber,
                evidence_number = _job.EvidenceNumber,
                description = _job.Description,
                notes = _job.Notes,
            })!;
        }

        public void Dispose() => _digests.Dispose();

        // ---- reading --------------------------------------------------------------------------

        /// <summary>What one pass of <see cref="ReadBlockAsync"/> produced.</summary>
        /// <param name="Bytes">Bytes placed in the block; 0 at the end of the source.</param>
        /// <param name="Bad">Ranges that could not be read and were zero-filled.</param>
        /// <param name="EntirelyUnreadable">True when bytes were produced and every one of them is filler.</param>
        private readonly record struct BlockRead(int Bytes, IReadOnlyList<UnreadableRange> Bad, bool EntirelyUnreadable);

        /// <summary>
        /// A failure of the medium. A cancelled read counts as one unless this job was stopped:
        /// Windows reports the requests in flight on a device that is unplugged as cancelled.
        /// </summary>
        private bool IsReadError(Exception ex) => ex is IOException || (ex is OperationCanceledException && !_ct.IsCancellationRequested);

        /// <summary>
        /// Fills <paramref name="block"/> from <paramref name="position"/>. A read failure is
        /// retried per the job, then the block is re-read in 4 KiB units, and a unit that still
        /// fails one sector at a time; sectors that cannot be read are zero-filled and listed.
        ///
        /// <para>The length of the source, when known, bounds the damage handling: a read is never
        /// asked to cross the end of the source, and a failure at or past the end is the end of the
        /// source rather than bad sectors. Raw devices on Windows report an error there instead of
        /// a zero-length read. With <paramref name="probePastEnd"/> the source is still probed past
        /// its declared length, so one that turns out longer (a file that grew) is read to its
        /// real end.</para>
        /// </summary>
        private async Task<BlockRead> ReadBlockAsync(long position, Memory<byte> block, bool probePastEnd)
        {
            var want = block.Length;
            var pastDeclaredEnd = false;
            if (_total is { } length)
            {
                if (position < length)
                {
                    want = (int)Math.Min(want, length - position);
                }
                else if (probePastEnd)
                {
                    pastDeclaredEnd = true;
                }
                else
                {
                    return new BlockRead(0, [], false);
                }
            }

            var attempts = _job.ReadErrorRetry ? Math.Max(0, _job.ReadErrorRetries) + 1 : 1;
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    Seek(position);
                    return new BlockRead(await ReadFullAsync(block[..want]).ConfigureAwait(false), [], false);
                }
                catch (Exception ex) when (IsReadError(ex))
                {
                    if (pastDeclaredEnd)
                    {
                        return new BlockRead(0, [], false);
                    }
                    // Retry, then go on to finer granularity.
                }
            }

            // Fallback: recover everything readable around the damage.
            var bad = new List<UnreadableRange>();
            var produced = 0;
            var readable = 0;
            var ended = false;
            for (int off = 0; off < want && !ended; off += CoarseUnit)
            {
                _ct.ThrowIfCancellationRequested();
                var unit = Math.Min(CoarseUnit, want - off);
                int n;
                try
                {
                    Seek(position + off);
                    n = await ReadFullAsync(block.Slice(off, unit)).ConfigureAwait(false);
                    readable += n;
                }
                catch (Exception ex) when (IsReadError(ex))
                {
                    // Something in this unit is unreadable; find out which sectors.
                    n = 0;
                    for (int so = 0; so < unit; so += SectorSize)
                    {
                        var len = Math.Min(SectorSize, unit - so);
                        var at = position + off + so;
                        int m;
                        try
                        {
                            Seek(at);
                            m = await ReadFullAsync(block.Slice(off + so, len)).ConfigureAwait(false);
                            readable += m;
                        }
                        catch (Exception e) when (IsReadError(e))
                        {
                            block.Span.Slice(off + so, len).Clear();
                            m = len;
                            Append(bad, new UnreadableRange(at, len));
                        }

                        n += m;
                        if (m < len)
                        {
                            break;   // genuine end of source inside this sector
                        }
                    }
                }

                produced += n;
                if (n < unit)
                {
                    ended = true;   // genuine end of source inside this block
                }
            }
            return new BlockRead(produced, bad, produced > 0 && readable == 0);
        }

        private void Seek(long position)
        {
            if (_source.CanSeek && _source.Position != position)
            {
                _source.Position = position;
            }
        }

        private async Task<int> ReadFullAsync(Memory<byte> buffer)
        {
            var filled = 0;
            while (filled < buffer.Length)
            {
                var n = await _source.ReadAsync(buffer[filled..], _ct).ConfigureAwait(false);
                if (n <= 0)
                {
                    break;
                }
                filled += n;
            }
            return filled;
        }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>
    /// The source's length when it reports a usable one. Zero is treated as unknown: block
    /// devices and other special files can report a length of 0 while holding data, and
    /// believing it would end the acquisition before the first byte.
    /// </summary>
    private static long? TryLength(Stream s)
    {
        try
        {
            if (!s.CanSeek)
            {
                return null;
            }
            var length = s.Length;
            return length > 0 ? length : null;
        }
        catch { return null; }
    }

    // ---- sources ------------------------------------------------------------------------------

    /// <summary>
    /// Opens a source for reading. A container <see cref="EvidenceOpener"/> can read is decoded
    /// transparently (this is how E01 to raw conversion works) and a split raw image is joined;
    /// a block device path (<c>\\.\PhysicalDrive0</c>, <c>/dev/sda</c>) is opened shared and
    /// unbuffered, with its real size; anything else is a plain file. A disk image in a format
    /// Cinder cannot read is refused.
    /// </summary>
    public static Stream OpenSource(string sourcePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        return IsDevicePath(sourcePath) ? DeviceStream.Open(sourcePath) : EvidenceOpener.OpenDisk(sourcePath);
    }

    /// <summary>
    /// True for the name of a device: a disk, a volume or a snapshot, as opposed to a file.
    /// A file inside a snapshot is a file.
    /// </summary>
    public static bool IsDevicePath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (path.StartsWith("/dev/", StringComparison.Ordinal))
        {
            return !path.StartsWith("/dev/shm/", StringComparison.Ordinal);   // an ordinary folder kept in memory
        }
        if (path.StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            return true;
        }
        const string Snapshot = @"\\?\GLOBALROOT\Device\HarddiskVolume";
        if (path.StartsWith(Snapshot, StringComparison.OrdinalIgnoreCase) || path.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase))
        {
            // Followed by nothing it is the volume; followed by a path it is a file on it.
            var name = path.IndexOf('\\', path.StartsWith(Snapshot, StringComparison.OrdinalIgnoreCase) ? Snapshot.Length : 4);
            return name < 0 || name == path.Length - 1;
        }
        return path.StartsWith(@"\\?\GLOBALROOT\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\?\PhysicalDrive", StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Thrown when an acquisition is stopped because the source stopped returning data, rather than
/// carried on as an image of zeros or passed off as complete. The partial image is kept under
/// its <c>.partial</c> name and the acquisition log marks it incomplete.
/// </summary>
public sealed class AcquisitionAbortedException : IOException
{
    public AcquisitionAbortedException(string message, long bytesAcquired, IReadOnlyList<string> partialPaths)
        : base(message)
    {
        BytesAcquired = bytesAcquired;
        PartialPaths = partialPaths;
    }

    /// <summary>Bytes written to the partial image, including zero-filled sectors.</summary>
    public long BytesAcquired { get; }

    /// <summary>The files holding the incomplete image.</summary>
    public IReadOnlyList<string> PartialPaths { get; }
}

/// <summary>Thrown when an unfinished image cannot be continued. Neither it nor its map was changed.</summary>
public sealed class CannotResumeException(string message) : IOException(message);
