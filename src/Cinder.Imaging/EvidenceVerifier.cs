using System.Diagnostics;
using Cinder.Imaging.Aff4;
using Cinder.Imaging.Ewf;

namespace Cinder.Imaging;

/// <summary>What reading an image again showed. "Nothing to compare with" is not a pass and not a failure.</summary>
public enum ImageVerdict
{
    /// <summary>Every recorded hash was reproduced and nothing in the image was damaged.</summary>
    Verified,

    /// <summary>A recorded hash was not reproduced, or parts of the image cannot be decoded.</summary>
    Failed,

    /// <summary>The image is readable, but there is no recorded hash to compare it with.</summary>
    Unverifiable,
}

/// <summary>Result of reading an image again.</summary>
/// <param name="Path">The image that was read.</param>
/// <param name="Container">"ewf", "aff4", "vhd", "vhdx" or "raw".</param>
/// <param name="Description">What was read, for a person.</param>
/// <param name="BytesRead">Size of the disk contents that were hashed.</param>
/// <param name="Md5">Computed now.</param>
/// <param name="Sha1">Computed now.</param>
/// <param name="Sha256">Computed now.</param>
/// <param name="RecordedMd5">Recorded when the image was made, or null.</param>
/// <param name="RecordedSha1">As <paramref name="RecordedMd5"/>.</param>
/// <param name="RecordedSha256">As <paramref name="RecordedMd5"/>.</param>
/// <param name="ReferenceSource">Where the recorded hashes come from; null when there are none.</param>
/// <param name="DamagedChunks">Chunks that could not be decoded or fail their own checksum.</param>
/// <param name="Warnings">
/// Everything else worth knowing about the image, whatever the verdict: a missing segment,
/// a damaged table, areas its acquisition could not read.
/// </param>
/// <param name="Verdict">The outcome.</param>
public sealed record ImageVerification(
    string Path,
    string Container,
    string Description,
    long BytesRead,
    string Md5,
    string Sha1,
    string Sha256,
    string? RecordedMd5,
    string? RecordedSha1,
    string? RecordedSha256,
    string? ReferenceSource,
    int DamagedChunks,
    IReadOnlyList<string> Warnings,
    ImageVerdict Verdict);

/// <summary>
/// Reads an image of any supported kind from start to end and compares it with the hashes
/// recorded when it was made: those inside an E01 or AFF4, or in a hash file beside a raw, VHD
/// or VHDX image. The one check behind the Verify screen and the command line.
/// </summary>
public static class EvidenceVerifier
{
    private const int BufferSize = 4 << 20;

    /// <summary>All reading, decoding and hashing happens off the calling thread.</summary>
    /// <exception cref="UnsupportedImageException">The file is an image in a format Cinder does not read.</exception>
    /// <exception cref="InvalidDataException">The file is damaged beyond opening, or not what its name says.</exception>
    public static Task<ImageVerification> VerifyAsync(string path, IProgress<ImageJobProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(() => ReadAsync(path, progress, ct), ct);
    }

    private static async Task<ImageVerification> ReadAsync(string path, IProgress<ImageJobProgress>? progress, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (EvidenceOpener.IsEwf(path))
        {
            using var ewf = EwfReader.Open(path);
            await using var s = ewf.OpenStream();
            var (bytes, now) = await HashAsync(s, progress, ct).ConfigureAwait(false);
            // The warnings grow while the media is read, so they are collected afterwards.
            if (!ewf.EndsWithDone)
            {
                warnings.Add("The last segment file expects another one after it. The image is incomplete: a segment is missing, or the acquisition never finished.");
            }
            warnings.AddRange(ewf.StructureWarnings);
            warnings.AddRange(ewf.IgnoredSegments.Select(f => "Not read, because it belongs to a different image: " + f));
            AddUnreadable(warnings, ewf.RecordedBadSectors.Count, ewf.RecordedBadSectors.Sum(r => r.Count) * ewf.BytesPerSector);
            return Judge(path, "ewf", $"E01 image, {ewf.SegmentCount:N0} segment file{(ewf.SegmentCount == 1 ? "" : "s")}", bytes, now,
                ewf.RecordedMd5, ewf.RecordedSha1, null, "inside the image", ewf.DamagedChunks.Count, warnings);
        }
        if (EvidenceOpener.IsAff4(path))
        {
            using var aff4 = Aff4Reader.Open(path);
            await using var s = aff4.OpenStream();
            var (bytes, now) = await HashAsync(s, progress, ct).ConfigureAwait(false);
            if (aff4.IsIncomplete)
            {
                warnings.Add("The image is marked as unfinished: its acquisition stopped before the end of the source.");
            }
            if (aff4.Images.Count > 1)
            {
                warnings.Add($"The container holds {aff4.Images.Count:N0} images. Only {aff4.ImageUrn} was read.");
            }
            AddUnreadable(warnings, aff4.UnreadableRanges.Count, aff4.UnreadableRanges.Sum(r => r.Length));
            if (aff4.UnknownRanges is { Count: > 0 } unknown)
            {
                warnings.Add($"The acquisition left out {unknown.Count:N0} area{(unknown.Count == 1 ? "" : "s")} of the source ({unknown.Sum(r => r.Length):N0} bytes). The image holds filler there.");
            }
            return Judge(path, "aff4", $"AFF4 container, image {aff4.ImageUrn}", bytes, now,
                aff4.RecordedMd5, aff4.RecordedSha1, aff4.RecordedSha256, "inside the image", aff4.DamagedChunks.Count, warnings);
        }
        else
        {
            // Opened first: a VMDK or a damaged container is refused here instead of being hashed as if it were a disk.
            await using var s = EvidenceOpener.OpenDisk(path);
            var kind = EvidenceOpener.VirtualDiskKind(path);
            var pieces = EvidenceOpener.FilesOf(path).Count;
            var (reference, source) = ReadCompanion(path, warnings);
            var (bytes, now) = await HashAsync(s, progress, ct).ConfigureAwait(false);
            var description = kind is not null ? $"{kind.ToUpperInvariant()} virtual disk (contents hashed, not the container file)"
                : pieces > 1 ? $"raw image in {pieces:N0} pieces" : "raw image";
            return Judge(path, kind ?? "raw", description, bytes, now,
                reference?.Length == 32 ? reference : null, reference?.Length == 40 ? reference : null, reference?.Length == 64 ? reference : null,
                source, 0, warnings);
        }
    }

    private static void AddUnreadable(List<string> warnings, int ranges, long bytes)
    {
        if (ranges > 0)
        {
            warnings.Add($"The acquisition itself could not read {ranges:N0} area{(ranges == 1 ? "" : "s")} of the source ({bytes:N0} bytes). The image holds filler there, and its hashes cover the filler.");
        }
    }

    private static async Task<(long Bytes, Digests Now)> HashAsync(Stream s, IProgress<ImageJobProgress>? progress, CancellationToken ct)
    {
        using var digests = new DigestSet(md5: true, sha1: true, sha256: true);
        var buffer = new byte[BufferSize];
        var clock = Stopwatch.StartNew();
        long done = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = await s.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (n == 0)
            {
                return (done, digests.Current());
            }
            await digests.AppendAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
            done += n;
            progress?.Report(new ImageJobProgress(done, s.Length, done / Math.Max(0.001, clock.Elapsed.TotalSeconds), 0, "verifying"));
        }
    }

    private static ImageVerification Judge(string path, string container, string description, long bytes, Digests now,
        string? md5, string? sha1, string? sha256, string? source, int damaged, List<string> warnings)
    {
        static bool Differs(string? recorded, string? computed) =>
            recorded is not null && !string.Equals(recorded, computed, StringComparison.OrdinalIgnoreCase);

        var none = md5 is null && sha1 is null && sha256 is null;
        var verdict = damaged > 0 || Differs(md5, now.Md5Hex) || Differs(sha1, now.Sha1Hex) || Differs(sha256, now.Sha256Hex) ? ImageVerdict.Failed
            : none ? ImageVerdict.Unverifiable : ImageVerdict.Verified;
        return new ImageVerification(path, container, description, bytes, now.Md5Hex!, now.Sha1Hex!, now.Sha256Hex!,
            md5, sha1, sha256, none ? null : source, damaged, warnings, verdict);
    }

    /// <summary>
    /// The hash recorded beside an image: a <c>.sha256</c>, <c>.sha1</c> or <c>.md5</c> file with
    /// its name, or its line in a <c>SHA256SUMS</c> style list.
    /// </summary>
    private static (string? Digest, string? Source) ReadCompanion(string imagePath, List<string> warnings)
    {
        var full = Path.GetFullPath(imagePath);
        var dir = Path.GetDirectoryName(full)!;
        foreach (var suffix in new[] { ".sha256", ".sha1", ".md5" })
        {
            foreach (var candidate in new[] { full + suffix, Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + suffix) }.Distinct())
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }
                // Both "<digest>" and "<digest>  <filename>" forms.
                var token = File.ReadLines(candidate).FirstOrDefault()?.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (IsDigest(token))
                {
                    return (token!.ToLowerInvariant(), Path.GetFileName(candidate));
                }
                warnings.Add($"{Path.GetFileName(candidate)} is beside the image but does not start with a hash, so it was not used.");
            }
        }
        foreach (var sums in new[] { "SHA256SUMS", "SHA256SUMS.txt", "MD5SUMS", "MD5SUMS.txt" })
        {
            var candidate = Path.Combine(dir, sums);
            if (!File.Exists(candidate))
            {
                continue;
            }
            foreach (var line in File.ReadLines(candidate))
            {
                // "<digest>  name" or "<digest> *name". The name may hold spaces.
                var cut = line.IndexOfAny([' ', '\t']);
                if (cut > 0 && IsDigest(line[..cut]) &&
                    string.Equals(Path.GetFileName(line[cut..].TrimStart(' ', '\t', '*').TrimEnd()), Path.GetFileName(full), StringComparison.OrdinalIgnoreCase))
                {
                    return (line[..cut].ToLowerInvariant(), sums);
                }
            }
        }
        return (null, null);
    }

    private static bool IsDigest(string? s) => s is { Length: 32 or 40 or 64 } && s.All(Uri.IsHexDigit);
}
