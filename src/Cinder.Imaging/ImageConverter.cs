using Cinder.Imaging.Ewf;

namespace Cinder.Imaging;

/// <summary>
/// Format conversion is acquisition from a container. E01 to raw decodes every chunk through
/// <see cref="EwfReader"/>, hashes as it streams, writes flat, and compares with the digests
/// the container recorded. Raw to E01 hashes the source as it is chunked and compressed, then
/// re-reads the finished container and checks it reproduces the same digest, so both
/// directions double as a verification.
/// </summary>
public static class ImageConverter
{
    /// <summary>
    /// <see cref="MatchesRecorded"/>: the written output, re-read, reproduces the digest computed
    /// while writing. <see cref="SourceMatchesRecorded"/>: the source container's own recorded
    /// acquisition hash reproduced while reading (null when the source recorded none).
    ///
    /// <para>A source container with chunks that could not be decoded yields an output with
    /// zeros where evidence was. That is never a success: both flags are then false whatever
    /// the hashes say, and <see cref="SourceDamagedChunks"/> says how many chunks were lost.
    /// <see cref="DamagedChunks"/> is the total across source and output, so a caller that only
    /// looks at it still sees the damage.</para>
    ///
    /// <para><see cref="MatchesRecorded"/> is null when the output was not checked to the end;
    /// <see cref="ImageJobResult.OutputCheck"/> of <see cref="Image"/> says why.
    /// <see cref="SourceWarnings"/> lists what is wrong with the source container apart from its
    /// chunks: segments left out, a checksum that does not hold, an acquisition that never
    /// finished.</para>
    /// </summary>
    public sealed record ConversionResult(
        ImageJobResult Image,
        string? RecordedMd5,
        string? RecordedSha1,
        int DamagedChunks,
        bool? MatchesRecorded,
        bool? SourceMatchesRecorded = null,
        int SourceDamagedChunks = 0,
        int OutputDamagedChunks = 0,
        IReadOnlyList<string>? SourceWarnings = null);

    /// <summary>
    /// Any supported source (raw, split raw, E01, AFF4, VHD, VHDX) to any in-process target. The
    /// output is re-read through the matching reader and must hash back to what was written; a
    /// container source is additionally checked against its recorded acquisition hash.
    ///
    /// <para>Cancelling while the output is written leaves nothing and throws. Cancelling while
    /// it is read back does not: the output is complete by then, and is reported as unchecked.</para>
    /// </summary>
    public static async Task<ConversionResult> ConvertAsync(
        string source, string output, ImageFormat format, string? examiner = null,
        int compressionLevel = 1, long segmentSizeMiB = 1500, bool verify = true,
        IProgress<ImageJobProgress>? progress = null, CancellationToken ct = default, bool overwrite = false)
    {
        if (!InProcessImager.Supports(format))
        {
            throw new NotSupportedException($"{format} cannot be written in-process.");
        }

        var job = new ImageJob(source, output, format, CompressionLevel: compressionLevel, SegmentSizeMiB: segmentSizeMiB,
            ExaminerName: examiner, Description: $"Converted from {Path.GetFileName(source)}", Overwrite: overwrite, VerifyAfter: verify);

        string? recordedMd5 = null, recordedSha1 = null;
        var warnings = new List<string>();
        ImageJobResult result;
        if (EvidenceOpener.IsEwf(source))
        {
            using var ewf = EwfReader.Open(source);
            await using var stream = ewf.OpenStream();
            result = await new InProcessImager().ImageStreamAsync(stream, job, progress, ct).ConfigureAwait(false);
            recordedMd5 = ewf.RecordedMd5;
            recordedSha1 = ewf.RecordedSha1;
            warnings.AddRange(ewf.StructureWarnings);
            warnings.AddRange(ewf.IgnoredSegments);
            if (!ewf.EndsWithDone)
            {
                warnings.Add("The E01 does not end with its closing section: the last segment is missing, or the acquisition never finished.");
            }
        }
        else if (EvidenceOpener.IsAff4(source))
        {
            using var aff4 = Aff4.Aff4Reader.Open(source);
            await using var stream = aff4.OpenStream();
            result = await new InProcessImager().ImageStreamAsync(stream, job, progress, ct).ConfigureAwait(false);
            recordedMd5 = aff4.RecordedMd5;
            recordedSha1 = aff4.RecordedSha1;
            if (aff4.IsIncomplete)
            {
                warnings.Add("The AFF4 is marked as the unfinished image of an acquisition that stopped early.");
            }
        }
        else
        {
            result = await new InProcessImager().ImageAsync(job, progress, ct).ConfigureAwait(false);
        }
        var sourceDamaged = (int)Math.Min(int.MaxValue, result.SourceDamagedChunks);

        bool? sourceOk = null;
        if (recordedMd5 is not null && result.Md5 is not null)
        {
            sourceOk = string.Equals(recordedMd5, result.Md5, StringComparison.OrdinalIgnoreCase);
        }
        else if (recordedSha1 is not null && result.Sha1 is not null)
        {
            sourceOk = string.Equals(recordedSha1, result.Sha1, StringComparison.OrdinalIgnoreCase);
        }
        if (sourceDamaged > 0)
        {
            // Zero-filled source chunks are a failed read of the source whether or not it
            // recorded a hash to disagree with.
            sourceOk = false;
        }

        var check = result.OutputCheck ?? new OutputCheck(OutputCheckStatus.NotRequested);
        bool? outputOk = check.Status switch
        {
            // The output may faithfully hold what was read, but what was read is not the evidence.
            _ when sourceDamaged > 0 => false,
            OutputCheckStatus.Matched => true,
            OutputCheckStatus.Mismatch or OutputCheckStatus.Failed => false,
            _ => null,
        };
        return new ConversionResult(result, recordedMd5, recordedSha1, sourceDamaged + check.DamagedChunks, outputOk, sourceOk,
            sourceDamaged, check.DamagedChunks, warnings);
    }

    /// <summary>
    /// E01 to raw. <see cref="ConversionResult.MatchesRecorded"/> compares with the hash the E01
    /// recorded when it was made; the raw file is not read back.
    /// </summary>
    public static async Task<ConversionResult> EwfToRawAsync(
        string sourceE01, string outputRaw, string? examiner = null,
        IProgress<ImageJobProgress>? progress = null, CancellationToken ct = default, bool overwrite = false)
    {
        var r = await ConvertAsync(sourceE01, outputRaw, ImageFormat.Raw, examiner, verify: false,
            progress: progress, ct: ct, overwrite: overwrite).ConfigureAwait(false);
        return r with { MatchesRecorded = r.SourceMatchesRecorded, SourceMatchesRecorded = null };
    }

    /// <summary>
    /// Raw to E01. <paramref name="verify"/> re-reads the finished chain and hashes it, which
    /// doubles the time and is what turns "written" into "verified"; leave it on unless the
    /// Verify tool will be run separately.
    /// </summary>
    public static async Task<ConversionResult> RawToEwfAsync(
        string sourceRaw, string outputE01, string? examiner = null, int compressionLevel = 1, long segmentSizeMiB = 1500,
        bool verify = true, IProgress<ImageJobProgress>? progress = null, CancellationToken ct = default, bool overwrite = false)
    {
        var r = await ConvertAsync(sourceRaw, outputE01, ImageFormat.Ewf, examiner, compressionLevel, segmentSizeMiB, verify,
            progress, ct, overwrite).ConfigureAwait(false);
        return r with { RecordedMd5 = r.Image.Md5, RecordedSha1 = r.Image.Sha1 };
    }
}
