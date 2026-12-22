namespace Cinder.Imaging;

/// <summary>
/// Configuration for a disk-imaging job. Passed to the imager sidecar verbatim.
///
/// <para><c>Overwrite</c> is false by default: the in-process imager then refuses to start,
/// with <see cref="OutputExistsException"/>, when the output already exists - the image itself,
/// its <c>.partial</c> working file, or for E01 any segment of the target chain - and touches
/// nothing. True replaces the existing image; for E01 the segments of the old image that the new
/// one does not reuse are removed when the new image is complete.</para>
/// </summary>
/// <param name="SourceDevice">Device, disk image or file to read.</param>
/// <param name="OutputPath">Where the finished image goes.</param>
/// <param name="Format">Format to write.</param>
/// <param name="CompressionLevel">0 stores, 1 is the usual level, 2 and up is smallest size (E01, AFF4).</param>
/// <param name="SegmentSizeMiB">Size of each E01 segment. Raised when the image would otherwise need too many.</param>
/// <param name="CaseNumber">Recorded in the image and the log.</param>
/// <param name="EvidenceNumber">Recorded in the image and the log.</param>
/// <param name="ExaminerName">Recorded in the image and the log.</param>
/// <param name="Description">Recorded in the image and the log.</param>
/// <param name="Notes">Recorded in the image and the log.</param>
/// <param name="ComputeMd5">Always on for E01 and AFF4, which record it.</param>
/// <param name="ComputeSha1">Always on for E01 and AFF4, which record it.</param>
/// <param name="ComputeSha256">Written to a companion file for raw, VHD and VHDX.</param>
/// <param name="ComputeBlake3">Sidecar only.</param>
/// <param name="ReadErrorRetry">Whether a failed block is read again as a whole first.</param>
/// <param name="ReadErrorRetries">How often.</param>
/// <param name="Overwrite">Replace an existing image.</param>
/// <param name="AbortAfterUnreadableMiB">
/// Unreadable megabytes in a row after which the source is taken to be gone and the job stops.
/// Null uses the imager's own limit. 0 never stops, for a disk with a large dead area; it is
/// ignored for a source of unknown size, where nothing else would end the job.
/// </param>
/// <param name="VerifyAfter">Read the finished image back and compare its hashes.</param>
/// <param name="KeepPartialOnStop">Keep the unfinished image when the job is cancelled. Without it a cancelled job leaves nothing.</param>
/// <param name="Resume">
/// Carry on with the unfinished raw image of an earlier run, using the map beside it: areas not
/// tried yet are read, then areas that failed are tried again. Raw images only.
/// </param>
public sealed record ImageJob(
    string SourceDevice,
    string OutputPath,
    ImageFormat Format,
    int CompressionLevel = 1,
    long SegmentSizeMiB = 2048,
    string? CaseNumber = null,
    string? EvidenceNumber = null,
    string? ExaminerName = null,
    string? Description = null,
    string? Notes = null,
    bool ComputeMd5 = true,
    bool ComputeSha1 = true,
    bool ComputeSha256 = true,
    bool ComputeBlake3 = false,
    bool ReadErrorRetry = true,
    int ReadErrorRetries = 2,
    bool Overwrite = false,
    int? AbortAfterUnreadableMiB = null,
    bool VerifyAfter = false,
    bool KeepPartialOnStop = false,
    bool Resume = false);

public sealed record ImageJobProgress(
    long BytesRead,
    long? TotalBytes,
    double Throughput,        // bytes/sec
    long BadSectors,
    string Phase);            // "reading" | "hashing" | "writing" | "verifying" | "done"

/// <summary>Outcome of an acquisition.</summary>
/// <param name="OutputPath">The finished image (first segment for a segmented format).</param>
/// <param name="BytesWritten">Bytes acquired from the source, bad sectors included; excludes <paramref name="PaddingBytes"/>.</param>
/// <param name="Md5">Digest of the media the image holds, including any sector padding.</param>
/// <param name="Sha1">As <paramref name="Md5"/>.</param>
/// <param name="Sha256">As <paramref name="Md5"/>.</param>
/// <param name="Blake3">As <paramref name="Md5"/>; sidecar only.</param>
/// <param name="BadSectors">Sectors of the source that could not be read and were zero-filled.</param>
/// <param name="Elapsed">Wall-clock duration.</param>
/// <param name="SourceDamagedChunks">
/// When the source was itself a container (E01, AFF4): chunks it could not decode and
/// zero-filled. Not bad sectors of this run, but the image holds filler where they were, and an
/// image with any is not a faithful copy of the original evidence.
/// </param>
/// <param name="PaddingBytes">
/// Zero bytes appended to bring the media up to a whole sector for formats that store whole
/// sectors (EWF, VHD, VHDX). The digests cover them.
/// </param>
/// <param name="SourceLength">
/// Size the source reported, or null when it reported none. Without it nobody can tell an image
/// that is complete from one whose source stopped early, and the result must be shown that way.
/// </param>
/// <param name="BadRanges">Where the bad sectors are, neighbours merged. Never cut short.</param>
/// <param name="SourceUnreadableRanges">
/// When the source was itself an image: the areas its own acquisition could not read, as that
/// image records them.
/// </param>
/// <param name="OutputCheck">What reading the finished image back showed.</param>
/// <param name="OutputPlaceNote">
/// Set when it could not be checked that the image was not written onto the disk being imaged.
/// </param>
public sealed record ImageJobResult(
    string OutputPath,
    long BytesWritten,
    string? Md5,
    string? Sha1,
    string? Sha256,
    string? Blake3,
    long BadSectors,
    TimeSpan Elapsed,
    long SourceDamagedChunks = 0,
    long PaddingBytes = 0,
    long? SourceLength = null,
    IReadOnlyList<UnreadableRange>? BadRanges = null,
    IReadOnlyList<UnreadableRange>? SourceUnreadableRanges = null,
    OutputCheck? OutputCheck = null,
    string? OutputPlaceNote = null);

/// <summary>How reading a finished image back ended.</summary>
public enum OutputCheckStatus
{
    /// <summary>It was not asked for.</summary>
    NotRequested,

    /// <summary>The image reads back and has the hashes computed while it was written.</summary>
    Matched,

    /// <summary>The image reads back as something else, or parts of it cannot be read.</summary>
    Mismatch,

    /// <summary>Cancelled before the end. The image itself is finished; it is only unchecked.</summary>
    Stopped,

    /// <summary>The image could not be opened or read.</summary>
    Failed,
}

/// <summary>Result of reading a finished image back.</summary>
/// <param name="Status">How it ended.</param>
/// <param name="Detail">Why the status is not <see cref="OutputCheckStatus.Matched"/>; null when it is.</param>
/// <param name="DamagedChunks">Chunks of the image that could not be decoded.</param>
public sealed record OutputCheck(OutputCheckStatus Status, string? Detail = null, int DamagedChunks = 0);
