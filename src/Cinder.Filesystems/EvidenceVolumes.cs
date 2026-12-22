using System.Globalization;
using Cinder.Core.Evidence;
using DiscUtils;

namespace Cinder.Filesystems;

/// <summary>
/// The one way Cinder goes through the volumes of an image: the whole image first (it may be a
/// bare volume, or a virtual disk with no partition table), then every partition. A partition
/// that cannot be opened, or that holds something Cinder does not read (BitLocker, XFS, APFS),
/// is recorded, because a listing that leaves out a partition without saying so reads as
/// "there was nothing else on the disk".
/// </summary>
public static class EvidenceVolumes
{
    /// <summary>
    /// Calls <paramref name="visit"/> with the whole image and an empty label. If it returns
    /// false (not a volume it recognises), calls it once per partition with a label naming the
    /// partition's first sector. <paramref name="keepGoing"/> stops the walk early. Set
    /// <paramref name="onlyNtfs"/> when looking for something only NTFS has: a FAT or ext
    /// partition is then not a gap, because it cannot hold what was asked for.
    /// </summary>
    public static void Visit(
        Stream image, Func<Stream, string, bool> visit, ScanCompleteness completeness,
        bool onlyNtfs = false, Func<bool>? keepGoing = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(visit);
        ArgumentNullException.ThrowIfNull(completeness);

        image.Position = 0;
        if (visit(image, ""))
        {
            return;
        }

        image.Position = 0;
        var manager = new VolumeManager();
        manager.AddDisk(image);
        var volumes = manager.GetLogicalVolumes();
        if (volumes.Length == 0)
        {
            if (Unsupported(image) is { } whole)
            {
                completeness.Add(ScanGapKind.UnreadVolume, "the whole image", whole);
            }
            return;
        }
        VisitEach(volumes.Select(v => (LabelOf(v), (Func<Stream>)(() => v.Open()))), visit, completeness, onlyNtfs, keepGoing, ct);
    }

    /// <summary>The partition loop on its own, so a test can hand it a partition that will not open.</summary>
    internal static void VisitEach(
        IEnumerable<(string Label, Func<Stream> Open)> volumes, Func<Stream, string, bool> visit,
        ScanCompleteness completeness, bool onlyNtfs, Func<bool>? keepGoing, CancellationToken ct)
    {
        foreach (var (label, open) in volumes)
        {
            ct.ThrowIfCancellationRequested();
            if (keepGoing is not null && !keepGoing())
            {
                return;
            }
            try
            {
                using var stream = open();
                if (visit(stream, label))
                {
                    continue;
                }
                var why = Unsupported(stream);
                if (onlyNtfs)
                {
                    // XFS cannot hold an NTFS journal; an encrypted volume may well be NTFS inside.
                    why = why is not null && why.StartsWith("it is encrypted", StringComparison.Ordinal) ? why : null;
                }
                else if (why is null && !IsBlankOrSwap(stream))
                {
                    why = "no NTFS, FAT, ext or ISO 9660 file system was found on it";
                }
                if (why is not null)
                {
                    completeness.Add(ScanGapKind.UnreadVolume, label, why);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                completeness.Add(ScanGapKind.UnreadVolume, label, ex.Message);
            }
        }
    }

    internal static string LabelOf(LogicalVolumeInfo v) =>
        v.PhysicalVolume is null
            ? $"[{v.Identity}]"   // spans partitions (a dynamic disk), so no single start sector names it
            : string.Create(CultureInfo.InvariantCulture, $"[part {v.PhysicalStartSector:N0}]");

    /// <summary>Names a volume Cinder knows but does not read, or null.</summary>
    internal static string? Unsupported(Stream s)
    {
        if (At(s, 3, "-FVE-FS-"u8)) return "it is encrypted with BitLocker; decrypt it first";
        if (At(s, 0, [0x4C, 0x55, 0x4B, 0x53, 0xBA, 0xBE])) return "it is encrypted with LUKS; decrypt it first";
        if (At(s, 3, "EXFAT   "u8)) return "it is exFAT, which Cinder does not read";
        if (At(s, 3, "ReFS\0"u8)) return "it is ReFS, which Cinder does not read";
        if (At(s, 0, "XFSB"u8)) return "it is XFS, which Cinder does not read";
        if (At(s, 32, "NXSB"u8)) return "it is APFS, which Cinder does not read";
        if (At(s, 1024, "H+"u8) || At(s, 1024, "HX"u8)) return "it is HFS+, which Cinder does not read";
        if (At(s, 0x10040, "_BHRfS_M"u8)) return "it is Btrfs, which Cinder does not read";
        if (At(s, 512, "LABELONE"u8)) return "it is a Linux LVM physical volume, which Cinder does not open";
        return null;
    }

    /// <summary>
    /// True for a partition with nothing to list: Linux swap, or one whose first mebibyte is all
    /// zeros (the reserved partition Windows puts on every GPT disk).
    /// </summary>
    private static bool IsBlankOrSwap(Stream s)
    {
        if (At(s, 4086, "SWAPSPACE2"u8))
        {
            return true;
        }
        s.Position = 0;
        var buffer = new byte[1 << 16];
        for (var i = 0; i < 16; i++)
        {
            var n = s.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (buffer.AsSpan(0, n).ContainsAnyExcept((byte)0))
            {
                return false;
            }
            if (n < buffer.Length)
            {
                break;
            }
        }
        return true;
    }

    internal static bool At(Stream s, long offset, ReadOnlySpan<byte> magic)
    {
        if (s.Length < offset + magic.Length)
        {
            return false;
        }
        s.Position = offset;
        Span<byte> have = stackalloc byte[magic.Length];
        return s.ReadAtLeast(have, have.Length, throwOnEndOfStream: false) == have.Length && have.SequenceEqual(magic);
    }
}
