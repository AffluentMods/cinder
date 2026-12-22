using System.Buffers.Binary;
using System.Globalization;
using Cinder.Core.Evidence;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Iso9660;
using DiscUtils.Ntfs;

namespace Cinder.Filesystems;

// DiscUtils marks its NTFS types as Windows only because writing needs Windows ACLs; reading does
// not (see DiscUtilsWalker, whose tests read NTFS images on Linux).
#pragma warning disable CA1416

/// <summary>A run of bytes no file uses, counted from the start of the image.</summary>
public sealed record FreeRegion(string Volume, long Offset, long Length);

/// <summary>
/// Which parts of an image no file is using, read from each file system's own allocation map:
/// the NTFS <c>$Bitmap</c>, the FAT itself, the ext block bitmaps. Space outside every partition
/// counts as free too. A volume whose map cannot be read is recorded as a gap, never quietly
/// treated as full. Slack at the end of allocated clusters is not free space and is not listed.
/// </summary>
public static class FreeSpaceMap
{
    /// <summary>
    /// Free regions in ascending order, neighbours merged. Null when the image holds no file
    /// system Cinder reads, in which case nothing is known about what is free.
    /// </summary>
    public static IReadOnlyList<FreeRegion>? Read(Stream image, ScanCompleteness completeness, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(completeness);

        var volumes = VolumeOffsets(image, out var allPlaced);
        var regions = new List<FreeRegion>();
        var recognised = 0;

        EvidenceVolumes.Visit(image, (stream, label) =>
        {
            long start = 0;
            if (label.Length > 0 && !volumes.TryGetValue(label, out start))
            {
                completeness.Add(ScanGapKind.UnreadVolume, label, "it spans several partitions, so its free space has no single place in the image");
                return true;
            }
            var before = regions.Count;
            try
            {
                if (!ReadVolume(stream, (offset, length) => Add(regions, label, start + offset, length), ct))
                {
                    return false;
                }
                recognised++;
                return true;
            }
            catch
            {
                regions.RemoveRange(before, regions.Count - before);
                throw;
            }
        }, completeness, ct: ct);

        if (recognised == 0)
        {
            return null;
        }
        if (volumes.Count > 0 && allPlaced && regions.All(r => r.Volume.Length > 0))
        {
            AddSpaceBetweenPartitions(image, regions, ct);
        }
        return [.. regions.OrderBy(r => r.Offset)];
    }

    private static void Add(List<FreeRegion> regions, string volume, long offset, long length)
    {
        if (length <= 0)
        {
            return;
        }
        if (regions.Count > 0 && regions[^1] is var last && last.Volume == volume && last.Offset + last.Length == offset)
        {
            regions[^1] = last with { Length = last.Length + length };
            return;
        }
        regions.Add(new FreeRegion(volume, offset, length));
    }

    private static Dictionary<string, long> VolumeOffsets(Stream image, out bool allPlaced)
    {
        allPlaced = true;
        var offsets = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var v in Volumes(image))
        {
            if (v.PhysicalVolume is null)
            {
                allPlaced = false;
                continue;
            }
            offsets[EvidenceVolumes.LabelOf(v)] = v.PhysicalStartSector * 512;
        }
        return offsets;
    }

    private static LogicalVolumeInfo[] Volumes(Stream image)
    {
        image.Position = 0;
        var manager = new VolumeManager();
        manager.AddDisk(image);
        return manager.GetLogicalVolumes();
    }

    private static void AddSpaceBetweenPartitions(Stream image, List<FreeRegion> regions, CancellationToken ct)
    {
        long at = 0;
        foreach (var v in Volumes(image).OrderBy(v => v.PhysicalStartSector))
        {
            ct.ThrowIfCancellationRequested();
            var start = v.PhysicalStartSector * 512;
            if (start > at)
            {
                regions.Add(new FreeRegion("outside the partitions", at, start - at));
            }
            at = Math.Max(at, start + v.Length);
        }
        if (image.Length > at)
        {
            regions.Add(new FreeRegion("outside the partitions", at, image.Length - at));
        }
    }

    private static bool ReadVolume(Stream s, Action<long, long> free, CancellationToken ct)
    {
        s.Position = 0;
        if (NtfsFileSystem.Detect(s))
        {
            ReadNtfs(s, free, ct);
            return true;
        }
        if (EvidenceVolumes.At(s, 1080, [0x53, 0xEF]))
        {
            ReadExt(s, free, ct);
            return true;
        }
        s.Position = 0;
        if (FatFileSystem.Detect(s))
        {
            ReadFat(s, free, ct);
            return true;
        }
        s.Position = 0;
        return CDReader.Detect(s);      // a disc image is written once and has no free space
    }

    /// <summary>Calls <paramref name="free"/> for every run of clear bits. Bit n is unit n, <paramref name="unit"/> bytes long.</summary>
    private static void FreeBits(ReadOnlySpan<byte> bitmap, long firstUnit, long units, long unit, long origin, Action<long, long> free)
    {
        long run = -1;
        for (long i = 0; i < units; i++)
        {
            var used = (bitmap[(int)(i >> 3)] & (1 << (int)(i & 7))) != 0;
            if (!used)
            {
                run = run < 0 ? i : run;
            }
            else if (run >= 0)
            {
                free(origin + (firstUnit + run) * unit, (i - run) * unit);
                run = -1;
            }
        }
        if (run >= 0)
        {
            free(origin + (firstUnit + run) * unit, (units - run) * unit);
        }
    }

    private static void ReadNtfs(Stream s, Action<long, long> free, CancellationToken ct)
    {
        s.Position = 0;
        using var fs = new NtfsFileSystem(s);
        fs.NtfsOptions.HideMetafiles = false;
        fs.NtfsOptions.HideHiddenFiles = false;
        fs.NtfsOptions.HideSystemFiles = false;
        using var bitmap = fs.OpenFile(@"\$Bitmap", FileMode.Open, FileAccess.Read);
        var block = new byte[1 << 20];
        long unit = 0;
        while (unit < fs.TotalClusters)
        {
            ct.ThrowIfCancellationRequested();
            var got = bitmap.ReadAtLeast(block, block.Length, throwOnEndOfStream: false);
            if (got == 0)
            {
                throw new IOException("its $Bitmap is shorter than the volume");
            }
            var units = Math.Min(got * 8L, fs.TotalClusters - unit);
            FreeBits(block, unit, units, fs.ClusterSize, 0, free);
            unit += units;
        }
    }

    private static void ReadFat(Stream s, Action<long, long> free, CancellationToken ct)
    {
        var b = new byte[512];
        s.Position = 0;
        s.ReadExactly(b);
        long sector = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(11));
        long perCluster = b[13];
        long reserved = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(14));
        long fats = b[16];
        long rootEntries = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(17));
        long total = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(19));
        total = total != 0 ? total : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(32));
        long fatSectors = BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(22));
        fatSectors = fatSectors != 0 ? fatSectors : BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(36));
        if (sector is not (512 or 1024 or 2048 or 4096) || perCluster == 0 || fats == 0 || fatSectors == 0)
        {
            throw new IOException("its FAT boot sector is damaged");
        }
        var data = reserved + fats * fatSectors + (rootEntries * 32 + sector - 1) / sector;
        var clusters = (total - data) / perCluster;
        var bits = clusters < 4085 ? 12 : clusters < 65525 ? 16 : 32;   // the count decides, as in Microsoft's specification

        var fat = new BufferedStream(new FatWindow(s, reserved * sector, fatSectors * sector), 1 << 20);
        var bytes = new byte[4];
        long run = -1;
        for (long c = 2; c < clusters + 2; c++)
        {
            if ((c & 0xFFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }
            uint entry;
            if (bits == 12)
            {
                fat.Position = c * 3 / 2;
                fat.ReadExactly(bytes, 0, 2);
                var pair = BinaryPrimitives.ReadUInt16LittleEndian(bytes);
                entry = (c & 1) == 0 ? pair & 0xFFFu : (uint)pair >> 4;
            }
            else
            {
                fat.Position = c * bits / 8;
                fat.ReadExactly(bytes, 0, bits / 8);
                entry = bits == 16 ? BinaryPrimitives.ReadUInt16LittleEndian(bytes) : BinaryPrimitives.ReadUInt32LittleEndian(bytes) & 0x0FFFFFFF;
            }
            if (entry == 0)
            {
                run = run < 0 ? c : run;
            }
            else if (run >= 0)
            {
                free((data + (run - 2) * perCluster) * sector, (c - run) * perCluster * sector);
                run = -1;
            }
        }
        if (run >= 0)
        {
            free((data + (run - 2) * perCluster) * sector, (clusters + 2 - run) * perCluster * sector);
        }
    }

    private static void ReadExt(Stream s, Action<long, long> free, CancellationToken ct)
    {
        var sb = new byte[1024];
        s.Position = 1024;
        s.ReadExactly(sb);
        uint U32(int o) => BinaryPrimitives.ReadUInt32LittleEndian(sb.AsSpan(o));

        var incompatible = U32(96);
        if ((incompatible & 0x10) != 0 || (U32(100) & 0x200) != 0 || U32(24) > 6 || U32(32) == 0)
        {
            throw new IOException("its ext layout (meta block groups or big allocation) is not one Cinder reads the free space of");
        }
        var is64 = (incompatible & 0x80) != 0;
        long blockSize = 1024L << (int)U32(24);
        long firstBlock = U32(20);
        long perGroup = U32(32);
        var blocks = U32(4) | (is64 ? (long)U32(0x150) << 32 : 0);
        var descriptorSize = is64 ? Math.Max((int)BinaryPrimitives.ReadUInt16LittleEndian(sb.AsSpan(254)), 32) : 32;
        if (perGroup > blockSize * 8 || blocks <= firstBlock)
        {
            throw new IOException("its ext superblock is damaged");
        }

        var groups = (blocks - firstBlock + perGroup - 1) / perGroup;
        var descriptor = new byte[descriptorSize];
        var bitmap = new byte[blockSize];
        for (long g = 0; g < groups; g++)
        {
            ct.ThrowIfCancellationRequested();
            s.Position = (firstBlock + 1) * blockSize + g * descriptorSize;
            s.ReadExactly(descriptor);
            long at = BinaryPrimitives.ReadUInt32LittleEndian(descriptor);
            if (descriptorSize >= 64)
            {
                at |= (long)BinaryPrimitives.ReadUInt32LittleEndian(descriptor.AsSpan(0x20)) << 32;
            }
            var units = Math.Min(perGroup, blocks - firstBlock - g * perGroup);
            if ((BinaryPrimitives.ReadUInt16LittleEndian(descriptor.AsSpan(0x12)) & 2) != 0)
            {
                Array.Clear(bitmap);        // BLOCK_UNINIT: no file has ever used this group
            }
            else
            {
                if (at <= 0 || at >= blocks)
                {
                    throw new IOException(string.Create(CultureInfo.InvariantCulture, $"block group {g} has no valid bitmap"));
                }
                s.Position = at * blockSize;
                s.ReadExactly(bitmap);
            }
            FreeBits(bitmap, firstBlock + g * perGroup, units, blockSize, 0, free);
        }
    }

    /// <summary>The first FAT as a stream of its own, so it can be read through a buffer.</summary>
    private sealed class FatWindow(Stream inner, long start, long length) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var want = (int)Math.Min(count, length - Position);
            if (want <= 0)
            {
                return 0;
            }
            inner.Position = start + Position;
            var got = inner.Read(buffer, offset, want);
            Position += got;
            return got;
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
