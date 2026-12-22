using System.IO.Compression;
using Cinder.Core.Evidence;
using Cinder.Filesystems;
using DiscUtils;
using DiscUtils.Fat;
using DiscUtils.Partitions;
using FluentAssertions;
using Xunit;

namespace Cinder.Core.Tests;

#pragma warning disable CA1416 // reading NTFS works on every platform; see DiscUtilsWalker

public sealed class FreeSpaceMapTests
{
    private static byte[] Unpack(string name)
    {
        using var gz = new GZipStream(File.OpenRead(Path.Combine(AppContext.BaseDirectory, "fixtures", name)), CompressionMode.Decompress);
        using var image = new MemoryStream();
        gz.CopyTo(image);
        return image.ToArray();
    }

    private static bool IsFree(IEnumerable<FreeRegion> regions, long at) => regions.Any(r => at >= r.Offset && at < r.Offset + r.Length);

    [Fact]
    public void Ext_free_blocks_match_what_dumpe2fs_lists()
    {
        var regions = FreeSpaceMap.Read(new MemoryStream(Unpack("ext4-free-space.img.gz")), new ScanCompleteness());

        regions!.Select(r => (r.Offset / 1024, (r.Offset + r.Length) / 1024 - 1)).Should().Equal((681L, 2048L), (2242L, 4096L), (5121L, 6143L));
    }

    [Fact]
    public void Ntfs_free_clusters_leave_out_every_cluster_a_file_has()
    {
        var image = Unpack("ntfs-walker-fixture-2.img.gz");
        var regions = FreeSpaceMap.Read(new MemoryStream(image), new ScanCompleteness())!;

        using var fs = new DiscUtils.Ntfs.NtfsFileSystem(new MemoryStream(image));
        // 1,359 clear bits among the volume's 2,039 clusters, counted outside this code. (The
        // library's own AvailableSpace also subtracts the padding bits after the last cluster.)
        regions.Sum(r => r.Length).Should().Be(1359L * 4096);
        foreach (var run in fs.PathToClusters(@"\invoice.pdf"))
        {
            IsFree(regions, run.Offset * fs.ClusterSize).Should().BeFalse();
        }
        IsFree(regions, 0).Should().BeFalse("the boot sector is in use");
    }

    [Theory]
    [InlineData(0)]         // a FAT12 floppy
    [InlineData(32)]        // FAT16
    [InlineData(600)]       // FAT32
    public void Fat_free_clusters_hold_the_deleted_file_and_not_the_one_that_is_left(int mebibytes)
    {
        var image = new SparseMemory(mebibytes == 0 ? 1_474_560 : (long)mebibytes << 20);
        var geometry = Geometry.FromCapacity(image.Length);
        var sectors = (int)(image.Length / 512);
        using (var fs = mebibytes == 0
            ? FatFileSystem.FormatFloppy(image, FloppyDiskType.HighDensity, "X")
            : FatFileSystem.FormatPartition(image, "X", geometry, 0, sectors, 0))
        {
            Write(fs, "keep.bin", 0xAA);
            Write(fs, "gone.bin", 0xBB);
            fs.DeleteFile("gone.bin");
        }

        var regions = FreeSpaceMap.Read(image, new ScanCompleteness())!;

        IsFree(regions, Find(image, 0xAA)).Should().BeFalse();
        IsFree(regions, Find(image, 0xBB)).Should().BeTrue();
        regions.Should().OnlyContain(r => r.Offset > 0 && r.Offset + r.Length <= image.Length);
    }

    [Fact]
    public void Space_outside_the_partitions_is_free_and_an_unreadable_partition_is_reported()
    {
        const int partition = 8 << 20;
        var image = new MemoryStream();
        image.SetLength(24L << 20);
        var table = BiosPartitionTable.Initialize(image, Geometry.FromCapacity(image.Length));
        table.CreatePrimaryBySector(2048, 2048 + partition / 512 - 1, BiosPartitionTypes.Ntfs, false);
        table.CreatePrimaryBySector(20480, 24575, BiosPartitionTypes.Ntfs, false);
        image.Position = 2048 * 512;
        image.Write(Unpack("ntfs-walker-fixture-2.img.gz"), 0, partition);
        image.Position = 20480 * 512 + 3;
        image.Write("-FVE-FS-"u8);

        var completeness = new ScanCompleteness();
        var regions = FreeSpaceMap.Read(image, completeness)!;

        IsFree(regions, 1000 * 512).Should().BeTrue("it lies before the first partition");
        IsFree(regions, 2048 * 512).Should().BeFalse("it is the boot sector of the first partition");
        IsFree(regions, (2048 + 16384 + 100) * 512).Should().BeTrue("it lies between the partitions");
        IsFree(regions, 21000 * 512).Should().BeFalse("nothing is known about that partition");
        completeness.Examples.Should().ContainSingle(g => g.Kind == ScanGapKind.UnreadVolume).Which.Reason.Should().Contain("BitLocker");
    }

    [Fact]
    public void An_image_without_a_file_system_is_not_called_free() =>
        FreeSpaceMap.Read(new MemoryStream(new byte[1 << 20]), new ScanCompleteness()).Should().BeNull();

    private static void Write(DiscFileSystem fs, string name, byte fill)
    {
        var content = new byte[40_000];
        Array.Fill(content, fill);
        using var s = fs.OpenFile(name, FileMode.Create);
        s.Write(content);
    }

    private static long Find(Stream s, byte fill)
    {
        var sector = new byte[512];
        for (long at = 0; at < s.Length; at += 512)
        {
            s.Position = at;
            s.ReadExactly(sector);
            if (!sector.AsSpan().ContainsAnyExcept(fill))
            {
                return at;
            }
        }
        throw new InvalidOperationException("the content is not in the image");
    }

    /// <summary>A large image that only holds the megabytes written to it.</summary>
    private sealed class SparseMemory(long length) : Stream
    {
        private readonly Dictionary<long, byte[]> _blocks = [];
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => true;
        public override long Length => length;
        public override long Position { get; set; }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(Math.Min(count, length - Position), (1 << 20) - (Position & 0xFFFFF));
            if (n <= 0)
            {
                return 0;
            }
            if (_blocks.TryGetValue(Position >> 20, out var block))
            {
                block.AsSpan((int)(Position & 0xFFFFF), n).CopyTo(buffer.AsSpan(offset));
            }
            else
            {
                buffer.AsSpan(offset, n).Clear();
            }
            Position += n;
            return n;
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                var n = (int)Math.Min(count, (1 << 20) - (Position & 0xFFFFF));
                if (!_blocks.TryGetValue(Position >> 20, out var block))
                {
                    _blocks[Position >> 20] = block = new byte[1 << 20];
                }
                buffer.AsSpan(offset, n).CopyTo(block.AsSpan((int)(Position & 0xFFFFF)));
                Position += n;
                offset += n;
                count -= n;
            }
        }

        public override long Seek(long offset, SeekOrigin origin) => Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => Position + offset,
            _ => length + offset,
        };

        public override void Flush() { }
        public override void SetLength(long value) { }
    }
}
