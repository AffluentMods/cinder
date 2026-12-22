using System.Diagnostics;
using Cinder.Imaging.Aff4;
using Cinder.Imaging.Ewf;

namespace Cinder.Imaging;

/// <summary>
/// Reads a finished image back through the reader for its format and compares it with the
/// hashes computed while it was written.
///
/// <para>The system may answer from memory for data it wrote moments ago, so a match proves that
/// the image was written as intended, not that every byte on the medium can be read. Verifying
/// again later, or on another computer, proves that.</para>
/// </summary>
internal static class OutputVerifier
{
    /// <summary>
    /// Checks an image. Cancelling ends the check, not the image: the result is then
    /// <see cref="OutputCheckStatus.Stopped"/> and nothing is thrown, because the image is
    /// finished and must not be reported as stopped.
    /// </summary>
    public static async Task<OutputCheck> CheckAsync(string path, ImageFormat format, ImageJobResult written,
        IProgress<ImageJobProgress>? progress, CancellationToken ct)
    {
        try
        {
            return await Task.Run(() => ReadBackAsync(path, format, written, progress, ct), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new OutputCheck(OutputCheckStatus.Stopped, "The check was stopped before the end. The image is finished but has not been checked.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return new OutputCheck(OutputCheckStatus.Failed, "The image could not be read back: " + ex.Message);
        }
    }

    private static async Task<OutputCheck> ReadBackAsync(string path, ImageFormat format, ImageJobResult written,
        IProgress<ImageJobProgress>? progress, CancellationToken ct)
    {
        if (written.Md5 is null && written.Sha1 is null && written.Sha256 is null)
        {
            return new OutputCheck(OutputCheckStatus.Failed, "No hash was computed while the image was written, so there is nothing to compare with.");
        }

        var problems = new List<string>();
        switch (format)
        {
            case ImageFormat.Ewf:
                {
                    using var ewf = EwfReader.Open(path);
                    await using var s = ewf.OpenStream();
                    await CompareAsync(s).ConfigureAwait(false);
                    problems.AddRange(ewf.StructureWarnings);
                    CompareRecorded(ewf.RecordedMd5, ewf.RecordedSha1);
                    if (!ewf.EndsWithDone)
                    {
                        problems.Add("the last segment is missing or cut short");
                    }
                    return Result(ewf.DamagedChunks.Count);
                }
            case ImageFormat.Aff4:
                {
                    using var aff4 = Aff4Reader.Open(path);
                    await using var s = aff4.OpenStream();
                    await CompareAsync(s).ConfigureAwait(false);
                    CompareRecorded(aff4.RecordedMd5, aff4.RecordedSha1);
                    return Result(aff4.DamagedChunks.Count);
                }
            default:
                {
                    // Raw is opened as the plain file it is, whatever its contents look like: the
                    // image of a source that starts like a container is still that source.
                    await using Stream s = format == ImageFormat.Raw
                        ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0, FileOptions.SequentialScan)
                        : EvidenceOpener.OpenDisk(path);
                    await CompareAsync(s).ConfigureAwait(false);
                    return Result(0);
                }
        }

        async Task CompareAsync(Stream s)
        {
            using var digests = new DigestSet(written.Md5 is not null, written.Sha1 is not null, written.Sha256 is not null);
            var buffer = new byte[1 << 20];
            var total = written.BytesWritten + written.PaddingBytes;
            var clock = Stopwatch.StartNew();
            long done = 0;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var n = await s.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }
                await digests.AppendAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                done += n;
                progress?.Report(new ImageJobProgress(done, total, done / Math.Max(0.001, clock.Elapsed.TotalSeconds), written.BadSectors, "verifying"));
            }
            if (done != total)
            {
                problems.Add($"it holds {done:N0} bytes where {total:N0} were written");
            }
            var now = digests.Current();
            Compare("MD5", written.Md5, now.Md5Hex);
            Compare("SHA-1", written.Sha1, now.Sha1Hex);
            Compare("SHA-256", written.Sha256, now.Sha256Hex);
        }

        void Compare(string name, string? expected, string? actual)
        {
            if (expected is not null && !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"its {name} is {actual} where {expected} was written");
            }
        }

        void CompareRecorded(string? md5, string? sha1)
        {
            if (!string.Equals(md5, written.Md5, StringComparison.OrdinalIgnoreCase) || !string.Equals(sha1, written.Sha1, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add("the hashes recorded inside it are not the ones that were computed");
            }
        }

        OutputCheck Result(int damaged)
        {
            if (damaged > 0)
            {
                problems.Insert(0, $"{damaged:N0} chunk(s) of it cannot be decoded");
            }
            return problems.Count == 0
                ? new OutputCheck(OutputCheckStatus.Matched)
                : new OutputCheck(OutputCheckStatus.Mismatch, "The image does not read back as written: " + string.Join("; ", problems) + ".", damaged);
        }
    }
}
