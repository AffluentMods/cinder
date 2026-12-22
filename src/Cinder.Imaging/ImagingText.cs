using System.Globalization;

namespace Cinder.Imaging;

/// <summary>
/// What an acquisition says to the examiner, in one place so that the screens and the command
/// line cannot disagree about what went wrong or leave a warning out.
/// </summary>
public static class ImagingText
{
    /// <summary>One line on how far a job is: bytes, share, speed and what is left, as far as they are known.</summary>
    public static string Progress(ImageJobProgress p)
    {
        ArgumentNullException.ThrowIfNull(p);
        var text = p.TotalBytes is { } total and > 0
            ? $"{p.BytesRead:N0} of {total:N0} bytes ({Percent(p)!.Value.ToString("0.0", CultureInfo.CurrentCulture)}%)"
            : $"{p.BytesRead:N0} bytes";
        if (p.Phase == "verifying")
        {
            text = "Reading the image back: " + text;
        }
        if (p.Throughput > 0)
        {
            text += $", {p.Throughput / 1_000_000:N0} MB/s";
            if (p.TotalBytes is { } all && all > p.BytesRead && (all - p.BytesRead) / p.Throughput is > 60 and < 100 * 3600 and var seconds)
            {
                var left = TimeSpan.FromSeconds(seconds);
                text += left.TotalHours >= 1 ? $", about {(int)left.TotalHours} h {left.Minutes} min left" : $", about {left.Minutes} min left";
            }
        }
        return p.BadSectors > 0 ? text + $", {p.BadSectors:N0} unreadable sector{S(p.BadSectors)}" : text;
    }

    /// <summary>How far a job is from 0 to 100, or null when the size of the source is not known.</summary>
    public static double? Percent(ImageJobProgress p)
    {
        ArgumentNullException.ThrowIfNull(p);
        return p.TotalBytes is { } total and > 0 ? Math.Clamp(100.0 * p.BytesRead / total, 0, 100) : null;
    }

    /// <summary>Everything about a finished image that keeps it from being an exact and proven copy. Empty when there is nothing.</summary>
    public static IReadOnlyList<string> Notes(ImageJobResult r, ImageFormat format)
    {
        ArgumentNullException.ThrowIfNull(r);
        var notes = new List<string>();
        if (r.PaddingBytes > 0)
        {
            notes.Add($"The source is not a whole number of sectors, so {r.PaddingBytes:N0} zero bytes were added to fill the last one. The hashes above cover the image as stored, padding included; the acquisition log also records the hashes of the source bytes alone.");
        }
        if (r.SourceLength is null)
        {
            notes.Add("WARNING: the source did not report its size. The image ends where the source stopped answering, and nothing shows that this was its real end. Compare the size with the label of the drive.");
        }
        if (r.BadSectors > 0)
        {
            var one = r.BadSectors == 1;
            notes.Add($"WARNING: {r.BadSectors:N0} sector{(one ? "" : "s")} could not be read and {(one ? "was" : "were")} filled with zeros. Their offsets are in the .log.json beside the image"
                + (format == ImageFormat.Ewf ? " and in the E01's own error list." : "."));
        }
        if (r.SourceDamagedChunks > 0)
        {
            notes.Add($"WARNING: the source container had {r.SourceDamagedChunks:N0} damaged chunk{S(r.SourceDamagedChunks)}; those regions are zeros in this image, and the hashes above describe the image, not the original media.");
        }
        if (r.SourceUnreadableRanges is { Count: > 0 } ranges)
        {
            notes.Add($"WARNING: the source is itself an image whose acquisition could not read {ranges.Count:N0} area{S(ranges.Count)} ({ranges.Sum(u => u.Length):N0} bytes). This image holds the same filler there. The areas are listed in the .log.json.");
        }
        if (r.OutputPlaceNote is not null)
        {
            notes.Add("WARNING: " + r.OutputPlaceNote);
        }
        return notes;
    }

    /// <summary>The outcome of reading the finished image back, or null when that was not asked for.</summary>
    public static string? Check(OutputCheck? check) => check?.Status switch
    {
        null or OutputCheckStatus.NotRequested => null,
        OutputCheckStatus.Matched => "Output check: passed. The output was read back and matches what was written.",
        OutputCheckStatus.Stopped => "Output check: stopped before the end. The image is finished, but it has not been checked. Use Image verify to check it.",
        _ => $"Output check: FAILED. {check.Detail} Do not use this file.",
    };

    /// <summary>How both ends of a conversion check out, and everything else to know about it.</summary>
    public static IReadOnlyList<string> Conversion(ImageConverter.ConversionResult r, ImageFormat format)
    {
        ArgumentNullException.ThrowIfNull(r);
        var lines = new List<string>
        {
            // With damaged chunks the flags are false because the source itself was damaged, not
            // because the conversion went wrong: say which.
            r.SourceDamagedChunks > 0
                ? $"WARNING: the source had {r.SourceDamagedChunks:N0} damaged chunk{S(r.SourceDamagedChunks)}. Those regions are zeros in the output, so the output is a faithful copy of a damaged image, not of the original media."
                : r.SourceMatchesRecorded switch
                {
                    true => "Source check: passed. The source matches the hash recorded when it was acquired.",
                    false => "Source check: FAILED. The source does not match the hash recorded when it was acquired; it has changed since acquisition.",
                    null => "Source check: not possible. The source carries no recorded hash to compare against.",
                },
        };
        if (Check(r.Image.OutputCheck) is { } check)
        {
            lines.Add(check);
        }
        lines.AddRange((r.SourceWarnings ?? []).Select(w => "WARNING, source: " + w));
        lines.AddRange(Notes(r.Image with { SourceDamagedChunks = 0 }, format));
        return lines;
    }

    /// <summary>The verdict on an image in a sentence, then one line for each warning.</summary>
    public static IReadOnlyList<string> Verdict(ImageVerification v)
    {
        ArgumentNullException.ThrowIfNull(v);
        var beside = v.Container is not ("ewf" or "aff4");
        var verdict = v.Verdict switch
        {
            ImageVerdict.Verified => beside
                ? "Verified: the image matches the hash file beside it."
                : "Verified: the image matches the hash recorded when it was acquired.",
            ImageVerdict.Unverifiable => beside
                ? "Cannot be verified: there is no hash file beside the image to compare against."
                : "Cannot be verified: this image records no acquisition hash to compare against.",
            _ when v.DamagedChunks > 0 => $"VERIFICATION FAILED: {v.DamagedChunks:N0} chunk{S(v.DamagedChunks)} of the image cannot be read correctly.",
            _ => beside
                ? "VERIFICATION FAILED: the image does not match the hash file beside it."
                : "VERIFICATION FAILED: the image does not match the hash recorded when it was acquired.",
        };
        return [verdict, .. v.Warnings.Select(w => "WARNING: " + w)];
    }

    /// <summary>Every hash of a verification, recorded and computed, as a table.</summary>
    public static string Details(ImageVerification v)
    {
        ArgumentNullException.ThrowIfNull(v);
        const string None = "none recorded";
        return $"""
            Source            : {v.Description}
            Bytes read        : {v.BytesRead:N0}
            Damaged chunks    : {v.DamagedChunks:N0}
            Recorded hashes   : {v.ReferenceSource ?? "none found"}

            Recorded MD5      : {v.RecordedMd5 ?? None}
            Computed MD5      : {v.Md5}
            Recorded SHA-1    : {v.RecordedSha1 ?? None}
            Computed SHA-1    : {v.Sha1}
            Recorded SHA-256  : {v.RecordedSha256 ?? None}
            Computed SHA-256  : {v.Sha256}
            """;
    }

    /// <summary>
    /// Why a job did not produce an image and what is left of it.
    /// <paramref name="howToReplace"/> completes "or ... if you are sure it is not needed", and
    /// <paramref name="howToContinue"/> says how an unfinished raw image is continued.
    /// </summary>
    public static string Failure(Exception ex, string output, string howToReplace, string howToContinue)
    {
        ArgumentNullException.ThrowIfNull(ex);
        switch (ex)
        {
            case OutputExistsException exists:
                return "Not started: there is already a file where the image would go ("
                    + string.Join(", ", exists.ExistingPaths.Select(Path.GetFileName))
                    + "). A name ending in .partial is what is left of an earlier run that failed. "
                    + $"Choose another output name, or {howToReplace} if you are sure it is not needed.";
            case ArgumentException:
                return "Not started: " + ex.Message.Split(" (Parameter")[0];
            case OutputIsSourceException or NotSupportedException:
                return "Not started: " + ex.Message;
            case CannotResumeException:
                return "Not continued: " + ex.Message;
            case AcquisitionAbortedException aborted:
                // The source kept failing. What was read is kept, clearly named as incomplete.
                return $"Imaging stopped: {ex.Message}{Environment.NewLine}"
                    + $"{aborted.BytesAcquired:N0} bytes were acquired before it stopped. They are kept as an INCOMPLETE image: "
                    + string.Join(", ", aborted.PartialPaths)
                    + ". The log beside it is marked incomplete. Do not treat it as a full image."
                    + Continue(output, howToContinue);
            case UnauthorizedAccessException:
                return $"Access denied: {ex.Message} Imaging a disk needs Cinder to be started as Administrator (Windows) or root (Linux).";
            default:
                return $"Failed: {ex.Message}{Environment.NewLine}" + (File.Exists(output + InProcessImager.PartialSuffix)
                    ? $"There is an unfinished image at {output}{InProcessImager.PartialSuffix}. Do not treat it as a full image." + Continue(output, howToContinue)
                    : "No image was made.");
        }
    }

    /// <summary>
    /// True when this failure left a new or longer unfinished image behind, which belongs in the
    /// custody log. A job that never got as far as writing did not, even when the remains of an
    /// earlier one are at the same place.
    /// </summary>
    /// <param name="ex">How the job ended.</param>
    /// <param name="output">Where the image was to go.</param>
    /// <param name="startedUtc">When this job started.</param>
    public static bool LeftUnfinishedImage(Exception ex, string output, DateTime startedUtc)
    {
        if (ex is OutputExistsException or OutputIsSourceException or CannotResumeException or ArgumentException or NotSupportedException)
        {
            return false;   // refused before anything was written
        }
        var partial = new FileInfo(output + InProcessImager.PartialSuffix);
        // Some file systems keep times to two seconds only.
        return partial.Exists && partial.LastWriteTimeUtc >= startedUtc.AddSeconds(-2);
    }

    /// <summary>What a cancelled job left behind.</summary>
    public static string Stopped(string output, string howToContinue) =>
        File.Exists(output + InProcessImager.PartialSuffix)
            ? $"Stopped. What was read is kept as an INCOMPLETE image: {output}{InProcessImager.PartialSuffix}." + Continue(output, howToContinue)
            : "Stopped. The unfinished image was deleted; nothing was left at the output path.";

    private static string Continue(string output, string how) => InProcessImager.CanResume(output) ? " " + how : "";

    private static string S(long n) => n == 1 ? "" : "s";
}
