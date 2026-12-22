using System.Security.Cryptography;
using Cinder.App.Services;
using Cinder.Core.Custody;
using Cinder.Core.Hashing;
using Cinder.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

public sealed partial class VerifyTool
{
    [ObservableProperty] private string? _imagePath;
    [ObservableProperty] private string? _resultText;
    [ObservableProperty] private string? _statusLine;

    /// <summary>
    /// Re-hashes an image and compares the result against a reference digest.
    ///
    /// <para>Runs entirely in-process. For an EWF container the reference is the acquisition
    /// hash recorded inside the container itself; for a raw image it's a <c>.sha256</c> /
    /// <c>.md5</c> companion file if one sits beside it.</para>
    ///
    /// <para>The three outcomes are kept distinct on purpose. "Verified" means a reference
    /// existed and matched; "mismatch" means one existed and did not; "unverifiable" means
    /// there was nothing to compare against. Collapsing the third case into a boolean is how a
    /// tool ends up showing a red ✗ for an image that is merely missing a recorded hash — or,
    /// worse, a green ✓ for one that was never actually checked.</para>
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task PickAndRunAsync(CancellationToken ct)
    {
        var path = await ToolDialog.PickFileAsync("Pick the image to verify");
        if (string.IsNullOrEmpty(path)) return;

        ImagePath = path;
        ResultText = null;
        StatusLine = "Verifying: reading the whole image again. Large images take a while.";
        try
        {
            if (EvidenceOpener.IsEwf(path))
            {
                await VerifyEwfAsync(path, ct);
            }
            else if (EvidenceOpener.IsAff4(path))
            {
                await VerifyAff4Async(path, ct);
            }
            else
            {
                await VerifyRawAsync(path, ct);
            }
        }
        catch (OperationCanceledException)
        {
            ResultText = null;
            StatusLine = "Stopped before the whole image was read. Nothing was verified.";
        }
        catch (Exception ex)
        {
            ResultText = null;
            StatusLine = $"Could not verify {System.IO.Path.GetFileName(path)}: {ex.Message}";
        }
    }

    private async Task VerifyEwfAsync(string path, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        using var reader = Cinder.Imaging.Ewf.EwfReader.Open(path);
        var progress = new Progress<long>(b => StatusLine = $"Verifying: {b:N0} bytes read so far");
        var r = await reader.VerifyAsync(progress, ct);

        ResultText = $"""
            Source            : E01 image, {reader.SegmentCount} segment file{(reader.SegmentCount == 1 ? "" : "s")}
            Bytes verified    : {r.BytesVerified:N0}
            Damaged chunks    : {r.DamagedChunkCount:N0}

            Recorded MD5      : {r.ExpectedMd5 ?? "— none recorded —"}
            Computed MD5      : {r.ComputedMd5}
            Recorded SHA-1    : {r.ExpectedSha1 ?? "— none recorded —"}
            Computed SHA-1    : {r.ComputedSha1}

            {r.Summary()}
            """;

        StatusLine = r.Md5Match is null && r.Sha1Match is null
            ? "Cannot be verified: this image records no acquisition hash to compare against."
            : r.Verified ? "Verified: the image matches the hash recorded when it was acquired."
            : "VERIFICATION FAILED: the image does not match the hash recorded when it was acquired.";
        if (!reader.EndsWithDone)
        {
            StatusLine += " WARNING: the last segment file expects another one after it. The image is incomplete; a segment is missing.";
        }
        if (reader.IgnoredSegments.Count > 0)
        {
            StatusLine += $" Note: {reader.IgnoredSegments.Count} file{(reader.IgnoredSegments.Count == 1 ? "" : "s")} beside the image look like later segments but belong to a different image and were not read: "
                + string.Join("; ", reader.IgnoredSegments) + ".";
        }

        // A verification is the custody event that matters most — record the digests and the
        // verdict, not just that the tool ran.
        await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceHashed, new
        {
            Image = path,
            Container = "ewf",
            reader.SegmentCount,
            r.BytesVerified,
            r.ExpectedMd5,
            r.ComputedMd5,
            r.ExpectedSha1,
            r.ComputedSha1,
            r.DamagedChunkCount,
            Verdict = r.Summary(),
        }, ct);
    }

    /// <summary>
    /// AFF4 records MD5 / SHA-1 / SHA-256 as <c>aff4:hash</c> literals on the image. Re-read
    /// the whole map and compare every digest that was recorded.
    /// </summary>
    private async Task VerifyAff4Async(string path, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        using var reader = Cinder.Imaging.Aff4.Aff4Reader.Open(path);
        await using var stream = reader.OpenStream();
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha1 = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        using var sha256 = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[4 * 1024 * 1024];
        long total = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var n = await stream.ReadAsync(buffer, ct);
            if (n == 0) break;
            md5.AppendData(buffer, 0, n);
            sha1.AppendData(buffer, 0, n);
            sha256.AppendData(buffer, 0, n);
            total += n;
            StatusLine = $"Verifying: {total:N0} bytes read so far";
        }
        var cMd5 = Convert.ToHexStringLower(md5.GetHashAndReset());
        var cSha1 = Convert.ToHexStringLower(sha1.GetHashAndReset());
        var cSha256 = Convert.ToHexStringLower(sha256.GetHashAndReset());

        bool? md5Ok = reader.RecordedMd5 is null ? null : reader.RecordedMd5 == cMd5;
        bool? sha1Ok = reader.RecordedSha1 is null ? null : reader.RecordedSha1 == cSha1;
        bool? sha256Ok = reader.RecordedSha256 is null ? null : reader.RecordedSha256 == cSha256;
        var any = md5Ok is not null || sha1Ok is not null || sha256Ok is not null;
        var verified = any && md5Ok != false && sha1Ok != false && sha256Ok != false && reader.DamagedChunks.Count == 0;

        ResultText = $"""
            Source            : AFF4 container, image {reader.ImageUrn}
            Bytes verified    : {total:N0}
            Damaged chunks    : {reader.DamagedChunks.Count:N0}

            Recorded MD5      : {reader.RecordedMd5 ?? "— none recorded —"}
            Computed MD5      : {cMd5}
            Recorded SHA-1    : {reader.RecordedSha1 ?? "— none recorded —"}
            Computed SHA-1    : {cSha1}
            Recorded SHA-256  : {reader.RecordedSha256 ?? "— none recorded —"}
            Computed SHA-256  : {cSha256}

            {(!any ? "UNVERIFIABLE: the container records no hash." : verified ? "VERIFIED: every recorded digest reproduces." : "FAILED: a recorded digest does not reproduce, or chunks were damaged.")}
            """;
        StatusLine = !any
            ? "Cannot be verified: this image records no acquisition hash to compare against."
            : verified ? "Verified: the image matches the hash recorded when it was acquired."
            : "VERIFICATION FAILED: the image does not match the hash recorded when it was acquired.";

        await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceHashed, new
        {
            Image = path,
            Container = "aff4",
            reader.ImageUrn,
            BytesVerified = total,
            reader.RecordedMd5,
            ComputedMd5 = cMd5,
            reader.RecordedSha1,
            ComputedSha1 = cSha1,
            reader.RecordedSha256,
            ComputedSha256 = cSha256,
            DamagedChunks = reader.DamagedChunks.Count,
            Verdict = !any ? "unverifiable" : verified ? "verified" : "failed",
        }, ct);
    }

    private async Task VerifyRawAsync(string path, CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        var hashes = new HashService();
        var progress = new Progress<long>(b => StatusLine = $"Verifying: {b:N0} bytes read so far");
        var virtualDisk = EvidenceOpener.VirtualDiskKind(path);
        var computed = virtualDisk is null
            ? await hashes.ComputeFileAsync(path, [HashAlgorithmKind.Md5, HashAlgorithmKind.Sha1, HashAlgorithmKind.Sha256], progress, ct)
            : await HashVirtualDiskAsync(path, progress, ct);

        var (reference, referenceSource) = ReadCompanionDigest(path);

        string verdict;
        if (reference is null)
        {
            verdict = "Unverifiable — no .sha256 / .md5 companion file found next to the image. " +
                      "The digests above are this run's measurement, not a check against a reference.";
            StatusLine = "Cannot be verified: there is no hash file beside the image to compare against.";
        }
        else
        {
            var match =
                string.Equals(reference, computed.Sha256, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reference, computed.Md5, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reference, computed.Sha1, StringComparison.OrdinalIgnoreCase);

            verdict = match
                ? $"Verified — matches the digest in {referenceSource}."
                : $"VERIFICATION FAILED — {referenceSource} expects {reference}, which matches none of the computed digests.";
            StatusLine = match
                ? "Verified: the image matches the hash file beside it."
                : "VERIFICATION FAILED: the image does not match the hash file beside it.";
        }

        ResultText = $"""
            Source            : {(virtualDisk is null ? "raw image" : $"{virtualDisk.ToUpperInvariant()} virtual disk (contents hashed, not the container file)")}
            Bytes verified    : {computed.BytesHashed:N0}

            Reference digest  : {reference ?? "— none found —"}{(referenceSource is null ? "" : $"  ({referenceSource})")}
            Computed MD5      : {computed.Md5}
            Computed SHA-1    : {computed.Sha1}
            Computed SHA-256  : {computed.Sha256}

            {verdict}
            """;

        await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.EvidenceHashed, new
        {
            Image = path,
            Container = "raw",
            computed.BytesHashed,
            computed.Md5,
            computed.Sha1,
            computed.Sha256,
            Reference = reference,
            ReferenceSource = referenceSource,
            Verdict = verdict,
        }, ct);
    }

    /// <summary>
    /// Looks for a digest recorded alongside the image — either <c>image.ext.sha256</c> style
    /// companions or a <c>SHA256SUMS</c>-style line naming the file. Returns the hex digest and
    /// the file it came from, or (null, null) when there is nothing to compare against.
    /// </summary>
    /// <summary>The digest of a VHD / VHDX is over the disk contents — what the imager hashed and what a mount exposes.</summary>
    private static async Task<MultiHashResult> HashVirtualDiskAsync(string path, IProgress<long> progress, CancellationToken ct)
    {
        await using var s = EvidenceOpener.Open(path);
        return await new HashService().ComputeAsync(s, [HashAlgorithmKind.Md5, HashAlgorithmKind.Sha1, HashAlgorithmKind.Sha256], progress, ct);
    }

    private static (string? Digest, string? Source) ReadCompanionDigest(string imagePath)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(imagePath)) ?? ".";
        var name = System.IO.Path.GetFileName(imagePath);

        foreach (var suffix in new[] { ".sha256", ".sha1", ".md5" })
        {
            foreach (var candidate in new[] { imagePath + suffix, System.IO.Path.Combine(dir, System.IO.Path.GetFileNameWithoutExtension(imagePath) + suffix) })
            {
                if (!File.Exists(candidate))
                {
                    continue;
                }
                var first = File.ReadLines(candidate).FirstOrDefault();
                if (string.IsNullOrWhiteSpace(first))
                {
                    continue;
                }
                // Both "<digest>" and "<digest>  <filename>" forms.
                var token = first.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                if (IsHexDigest(token))
                {
                    return (token!.ToLowerInvariant(), System.IO.Path.GetFileName(candidate));
                }
            }
        }

        foreach (var sums in new[] { "SHA256SUMS", "SHA256SUMS.txt", "MD5SUMS", "MD5SUMS.txt" })
        {
            var candidate = System.IO.Path.Combine(dir, sums);
            if (!File.Exists(candidate))
            {
                continue;
            }
            foreach (var line in File.ReadLines(candidate))
            {
                var parts = line.Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 &&
                    IsHexDigest(parts[0]) &&
                    string.Equals(System.IO.Path.GetFileName(parts[^1]), name, StringComparison.OrdinalIgnoreCase))
                {
                    return (parts[0].ToLowerInvariant(), sums);
                }
            }
        }

        return (null, null);
    }

    private static bool IsHexDigest(string? s) =>
        s is { Length: 32 or 40 or 64 } && s.All(Uri.IsHexDigit);
}
