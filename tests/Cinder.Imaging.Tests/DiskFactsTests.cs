using System.Text;
using FluentAssertions;
using Xunit;

namespace Cinder.Imaging.Tests;

/// <summary>
/// How disks are recognised and described, and the map of an unfinished image. Everything here
/// works on made-up answers of the system; no disk is asked or opened.
/// </summary>
public sealed class DiskFactsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-disks").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    // ---- names -----------------------------------------------------------------------------------

    [Theory]
    [InlineData(@"\\.\PhysicalDrive0", true)]
    [InlineData(@"\\.\E:", true)]
    [InlineData(@"\\?\PhysicalDrive3", true)]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy12", true)]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy12\", true)]
    [InlineData(@"\\?\GLOBALROOT\Device\HarddiskVolumeShadowCopy12\Users\a.dat", false)]
    [InlineData(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\", true)]
    [InlineData(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\a.dd", false)]
    [InlineData(@"\\?\C:\images\disk.dd", false)]
    [InlineData("/dev/nvme0n1", true)]
    [InlineData("/dev/shm/disk.dd", false)]
    [InlineData("/evidence/disk.dd", false)]
    public void Device_names_are_told_from_file_names(string path, bool device) =>
        InProcessImager.IsDevicePath(path).Should().Be(device);

    // ---- Windows answers ----------------------------------------------------------------------------

#pragma warning disable CA1416 // only the parsers are called, which run anywhere
    [Fact]
    public void Model_and_serial_come_out_of_a_storage_descriptor()
    {
        var d = new byte[128];
        d[10] = 1;                                         // removable
        BitConverter.GetBytes(40).CopyTo(d, 12);           // vendor
        BitConverter.GetBytes(50).CopyTo(d, 16);           // product
        BitConverter.GetBytes(80).CopyTo(d, 24);           // serial
        BitConverter.GetBytes(7).CopyTo(d, 28);            // USB
        Encoding.ASCII.GetBytes("ACME    ").CopyTo(d, 40);
        Encoding.ASCII.GetBytes("Portable SSD\0").CopyTo(d, 50);
        Encoding.ASCII.GetBytes("   00S3R14L\0").CopyTo(d, 80);

        WindowsDisks.ParseDescriptor(d).Should().Be(("ACME Portable SSD", "00S3R14L", "USB", true));

        BitConverter.GetBytes(4000).CopyTo(d, 24);
        WindowsDisks.ParseDescriptor(d).Serial.Should().BeNull("an offset past the answer points at nothing");
        WindowsDisks.ParseDescriptor([]).Should().Be((null, null, null, null));
    }

    [Fact]
    public void Volume_extents_and_geometry_are_read()
    {
        var d = new byte[8 + 2 * 24];
        BitConverter.GetBytes(2).CopyTo(d, 0);
        BitConverter.GetBytes(3).CopyTo(d, 8);
        BitConverter.GetBytes(1048576L).CopyTo(d, 16);
        BitConverter.GetBytes(5000L).CopyTo(d, 24);
        BitConverter.GetBytes(4).CopyTo(d, 32);
        BitConverter.GetBytes(7000L).CopyTo(d, 48);
        WindowsDisks.ParseExtents(d).Should().Equal(new DiskExtent("disk 3", 1048576, 5000), new DiskExtent("disk 4", 0, 7000));
        WindowsDisks.ParseExtents(d[..40]).Should().HaveCount(1, "an answer cut short yields only what is whole");

        var g = new byte[32];
        BitConverter.GetBytes(4096).CopyTo(g, 20);
        BitConverter.GetBytes(8_000_000_000L).CopyTo(g, 24);
        WindowsDisks.ParseGeometry(g).Should().Be((8_000_000_000L, 4096));
        WindowsDisks.ParseGeometry(new byte[8]).Should().Be((null, null));
    }
#pragma warning restore CA1416

    // ---- Linux records --------------------------------------------------------------------------------

    private void Put(string path, string text)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text + "\n");
    }

    private void Link(string path, string target)
    {
        var full = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        Directory.CreateSymbolicLink(full, Path.Combine(_dir, target));
    }

    /// <summary>One USB disk with a partition, one SATA disk whose partition carries the mapped root volume.</summary>
    private void PutSysfs()
    {
        foreach (var (disk, partition, start) in new[] { ("sdb", "sdb1", 2048), ("sda", "sda2", 4096) })
        {
            Put($"sys/devices/{disk}/size", "1000000");
            Put($"sys/devices/{disk}/ro", disk == "sdb" ? "1" : "0");
            Put($"sys/devices/{disk}/removable", "0");
            Put($"sys/devices/{disk}/dev", disk == "sdb" ? "8:16" : "8:0");
            Put($"sys/devices/{disk}/queue/logical_block_size", "512");
            Put($"sys/devices/{disk}/queue/physical_block_size", "4096");
            Put($"sys/devices/{disk}/device/vendor", disk == "sdb" ? "ACME" : "ATA");
            Put($"sys/devices/{disk}/device/model", disk == "sdb" ? "Portable" : "Internal 1");
            Put($"sys/devices/{disk}/{partition}/partition", partition[^1..]);
            Put($"sys/devices/{disk}/{partition}/start", $"{start}");
            Put($"sys/devices/{disk}/{partition}/size", "800000");
            Link($"sys/block/{disk}", $"sys/devices/{disk}");
            Link($"sys/class/block/{disk}", $"sys/devices/{disk}");
            Link($"sys/class/block/{partition}", $"sys/devices/{disk}/{partition}");
        }
        Put("run/udev/data/b8:16", "S:disk/by-id/usb\nE:ID_SERIAL_SHORT=SN-77\nE:ID_BUS=usb");
        Put("sys/devices/virtual/dm-0/size", "700000");
        Link("sys/devices/virtual/dm-0/slaves/sda2", "sys/devices/sda/sda2");
        Link("sys/block/dm-0", "sys/devices/virtual/dm-0");
        Link("sys/class/block/dm-0", "sys/devices/virtual/dm-0");
        Link("sys/dev/block/253:0", "sys/devices/virtual/dm-0");
        Link("sys/dev/block/8:17", "sys/devices/sdb/sdb1");
        Put("proc/self/mountinfo",
            "22 1 253:0 / / rw,relatime shared:1 - ext4 /dev/mapper/root rw\n" +
            "40 22 8:17 / /media/my\\040disk rw - vfat /dev/sdb1 rw\n" +
            "41 22 0:50 / /pool rw - btrfs /dev/sdb1 rw\n" +
            "42 22 0:51 / /net rw - nfs server:/x rw");
    }

    [Fact]
    public void Linux_disks_are_described_and_traced_to_the_metal()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;   // made of symbolic links, which Windows reserves for administrators
        }
        PutSysfs();
        var disks = new LinuxDisks(_dir);

        disks.List().Should().Equal(
            new BlockDevice("/dev/sda", "Internal 1", null, 512_000_000, 512, 4096, null, false, false, IsSystemDisk: true),
            new BlockDevice("/dev/sdb", "ACME Portable", "SN-77", 512_000_000, 512, 4096, "USB", false, true));
        disks.Describe("/dev/sdb1").Should().Be(new BlockDevice("/dev/sdb1", "ACME Portable", "SN-77", 409_600_000, 512, 4096, "USB", false, true));
        disks.Describe("/dev/nothing").Should().BeNull();

        disks.OfDevice("/dev/sdb").Should().Equal(new DiskExtent("sdb", 0, long.MaxValue));
        disks.OfDevice("/dev/sdb1").Should().Equal(new DiskExtent("sdb", 1048576, 409_600_000));
        disks.OfDevice("/dev/dm-0").Should().Equal(new DiskExtent("sda", 2097152, 409_600_000));

        disks.OfFile("/cinder-none/image.dd").Should().Equal(new DiskExtent("sda", 2097152, 409_600_000));
        disks.OfFile("/media/my disk/image.dd").Should().Equal(new DiskExtent("sdb", 1048576, 409_600_000));
        disks.OfFile("/pool/image.dd").Should().Equal(new DiskExtent("sdb", 1048576, 409_600_000));
        disks.OfFile("/net/image.dd").Should().BeNull("a share is on no disk of this computer");
    }

    [Fact]
    public void Mount_points_with_spaces_are_unescaped() =>
        LinuxDisks.Unescape(@"/media/my\040disk\134x é").Should().Be(@"/media/my disk\x é");

    // ---- the map ---------------------------------------------------------------------------------------

    [Fact]
    public void The_map_always_covers_the_source_exactly()
    {
        const int size = 4000;
        var rnd = new Random(7);
        var map = new AcquisitionMap(size);
        var model = Enumerable.Repeat(AcquisitionMap.Untried, size).ToArray();
        for (int i = 0; i < 2000; i++)
        {
            var (at, length) = (rnd.Next(size + 50), rnd.Next(400));
            var status = "+-?"[rnd.Next(3)];
            map.Set(at, length, status);
            for (int k = at; k < Math.Min(size, at + length); k++) model[k] = status;

            var runs = map.Runs().ToList();
            var flat = string.Concat(runs.Select(r => new string(r.Status, (int)r.Length)));
            flat.Should().Be(new string(model));
            runs.Zip(runs.Skip(1)).Should().OnlyContain(p => p.First.Status != p.Second.Status, "equal neighbours are one run");
        }

        map.Facts["serial"] = "S: 1";
        var again = AcquisitionMap.Parse(map.ToText());
        again.Runs().Should().Equal(map.Runs());
        again.Facts.Should().Equal(map.Facts);
    }

    [Fact]
    public void A_ddrescue_map_can_be_read()
    {
        var map = AcquisitionMap.Parse("""
            # Mapfile. Created by GNU ddrescue version 1.27
            # Command line: ddrescue /dev/sdb image map
            # current_pos  current_status  current_pass
            0x00120000     ?               1
            #      pos        size  status
            0x00000000  0x00100000  +
            0x00100000  0x00000200  -
            0x00100200  0x00001E00  /
            0x00102000  0x0001E000  *
            0x00120000  0x000E0000  ?
            """);
        map.Size.Should().Be(0x200000);
        map.Ranges(AcquisitionMap.Bad).Should().Equal(new UnreadableRange(0x100000, 0x20000));
        map.Ranges(AcquisitionMap.Untried).Should().Equal(new UnreadableRange(0x120000, 0xE0000));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0x0 ? 1\n0x0 0x100 +\n0x200 0x100 +\n")]    // a hole
    [InlineData("0x0 ? 1\n0x0 0x100 +\n0x80 0x100 +\n")]     // an overlap
    [InlineData("0x0 ? 1\n0x0 0xZZ +\n")]
    public void A_damaged_map_is_refused(string text)
    {
        var act = () => AcquisitionMap.Parse(text);
        act.Should().Throw<InvalidDataException>();
    }
}
