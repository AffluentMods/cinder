using System.IO.Compression;
using System.Security.Principal;
using System.Text;
using DiscUtils;
using DiscUtils.Ntfs;

// Builds tests/fixtures/ntfs-walker-fixture.img.gz for DiscUtilsWalkerTests, and
// ntfs-walker-fixture-2.img.gz (hidden files, streams, timestomping, deleted folders, a damaged
// record) for WalkerNtfsRecordTests.
//
// Windows only: DiscUtils formats NTFS through System.Security.Principal.SecurityIdentifier,
// which throws PlatformNotSupportedException everywhere else. The walker under test only
// reads, so the tests run on every OS against this image.
//
// Usage (from the repo root):  dotnet run --project tools/ntfs-fixture-gen -- tests/fixtures
//
// Layout must stay in sync with the assertions in DiscUtilsWalkerTests.

var outDir = args.Length > 0 ? args[0] : "tests/fixtures";
const long size = 8L << 20;
const int recordSize = 1024;          // DiscUtils' MFT record size; verified below via the FILE magic

var image = new MemoryStream();
image.SetLength(size);
var geo = Geometry.FromCapacity(size);
long deletedRecordOffset;
using (var fs = NtfsFileSystem.Format(image, "CINDER", geo, 0, geo.TotalSectorsLong))
{
    fs.CreateDirectory(@"Users\alice");
    Write(fs, @"Users\alice\notes.txt", Encoding.ASCII.GetBytes("hello evidence"));   // 14 bytes
    Write(fs, @"readme.md", new byte[1234]);
    Write(fs, @"kernel32.dll", Encoding.ASCII.GetBytes("known good bytes"));           // hash-set fixture
    Write(fs, @"unknown.bin", [1, 2, 3]);
    Write(fs, @"big.bin", new byte[100_000]);                                          // over a 50 KB hash limit
    for (int i = 0; i < 30; i++)
    {
        Write(fs, $"f{i:D2}.txt", [(byte)i]);
    }

    // Deleted the way Windows does it: clear the in-use bit, keep every attribute.
    Write(fs, @"secret-plans.docx", new byte[4096]);
    var index = fs.GetFileId(@"secret-plans.docx") & 0xFFFF_FFFF_FFFFL;
    var mftFirstCluster = fs.PathToClusters(@"$MFT")[0].Offset;
    deletedRecordOffset = fs.ClusterToOffset(mftFirstCluster) + index * recordSize;

    // Deleted the way DiscUtils does it: the record is reset, nothing survives.
    Write(fs, @"gone.bin", new byte[512]);
    fs.DeleteFile(@"gone.bin");
}

var bytes = image.GetBuffer();
if (Encoding.ASCII.GetString(bytes, (int)deletedRecordOffset, 4) != "FILE")
{
    throw new InvalidOperationException("MFT record offset did not land on a FILE record — record size assumption is wrong.");
}
bytes[deletedRecordOffset + 0x16] &= 0xFE;   // MFT_RECORD_IN_USE = 0x0001

Save("ntfs-walker-fixture.img.gz", bytes);
Console.WriteLine($"deleted record at {deletedRecordOffset}");

// ---- the second image ------------------------------------------------------------------

image = new MemoryStream();
image.SetLength(size);
var records = new Dictionary<string, long>();
using (var fs = NtfsFileSystem.Format(image, "CINDER2", geo, 0, geo.TotalSectorsLong, new NtfsFormatOptions
{
    // A made-up account, so the image does not carry the identity of the machine that built it.
    ComputerAccount = new SecurityIdentifier("S-1-5-21-1000000001-1000000002-1000000003"),
}))
{
    fs.NtfsOptions.HideHiddenFiles = false;
    fs.NtfsOptions.HideSystemFiles = false;
    fs.NtfsOptions.ShortNameCreation = ShortFileNameOption.Disabled;

    // Hidden and system, the way Windows and malware both mark things.
    fs.CreateDirectory(@"Users\bob\AppData");
    Write(fs, @"Users\bob\AppData\settings.ini", new byte[40]);
    fs.SetAttributes(@"Users\bob\AppData", FileAttributes.Directory | FileAttributes.Hidden);
    Write(fs, @"pagefile.sys", new byte[64]);
    fs.SetAttributes(@"pagefile.sys", FileAttributes.Hidden | FileAttributes.System);

    // Alternate data streams: two in the file's own record, and enough to spill into others.
    Write(fs, @"invoice.pdf", new byte[5000]);
    Write(fs, @"invoice.pdf:payload.exe", new byte[777]);
    Write(fs, @"invoice.pdf:Zone.Identifier", Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3"));
    Write(fs, @"many.txt", new byte[10]);
    for (int i = 0; i < 20; i++)
    {
        Write(fs, $"many.txt:stream-number-{i:D3}", new byte[100 + i]);
    }

    Write(fs, @"stomped.txt", new byte[12]);
    Write(fs, @"broken.txt", new byte[33]);

    // Deleted below: a folder with a file in it, and a file whose 8.3 alias is the longer name.
    fs.CreateDirectory(@"Users\bob\plans");
    Write(fs, @"Users\bob\plans\budget.xlsx", new byte[3000]);
    Write(fs, @"a b.c", new byte[7]);
    fs.SetShortName(@"a b.c", "AB~1.C");

    // Enough entries that the folder index moves out of the MFT record into its own clusters.
    fs.CreateDirectory(@"crowded");
    for (int i = 0; i < 60; i++)
    {
        Write(fs, $@"crowded\inner{i:D2}.dat", [(byte)i]);
    }

    var mft = fs.ClusterToOffset(fs.PathToClusters(@"$MFT")[0].Offset);
    foreach (var p in new[] { @"stomped.txt", @"broken.txt", @"Users\bob\plans", @"Users\bob\plans\budget.xlsx", @"a b.c" })
    {
        records[p] = mft + (fs.GetFileId(p) & 0xFFFF_FFFF_FFFFL) * recordSize;
    }
}

bytes = image.GetBuffer();
foreach (var (p, at) in records)
{
    if (Encoding.ASCII.GetString(bytes, (int)at, 4) != "FILE")
    {
        throw new InvalidOperationException($"No FILE record for {p} where it was expected.");
    }
}

// $STANDARD_INFORMATION is the first attribute: header at the offset in 0x14, value 0x18 on.
var stomped = (int)records[@"stomped.txt"];
var si = stomped + BitConverter.ToUInt16(bytes, stomped + 0x14) + 0x18;
var forged = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc).AddTicks(1234567).ToFileTimeUtc();
BitConverter.TryWriteBytes(bytes.AsSpan(si), forged);          // created
BitConverter.TryWriteBytes(bytes.AsSpan(si + 8), forged);      // modified

bytes[records[@"broken.txt"]] = (byte)'X';                     // no longer a FILE record

// Deleted the way Windows does it: in-use bit cleared, sequence number up by one.
foreach (var p in new[] { @"Users\bob\plans", @"Users\bob\plans\budget.xlsx", @"a b.c" })
{
    var at = (int)records[p];
    bytes[at + 0x16] &= 0xFE;
    BitConverter.TryWriteBytes(bytes.AsSpan(at + 0x10), (ushort)(BitConverter.ToUInt16(bytes, at + 0x10) + 1));
}
Save("ntfs-walker-fixture-2.img.gz", bytes);

void Save(string name, byte[] raw)
{
    Directory.CreateDirectory(outDir);
    var gz = Path.Combine(outDir, name);
    using (var o = File.Create(gz))
    using (var z = new GZipStream(o, CompressionLevel.SmallestSize))
    {
        z.Write(raw, 0, (int)size);
    }
    Console.WriteLine($"wrote {gz} ({new FileInfo(gz).Length:N0} bytes gz, {size:N0} raw)");
}

static void Write(NtfsFileSystem fs, string path, byte[] content)
{
    using var s = fs.OpenFile(path, FileMode.Create, FileAccess.ReadWrite);
    s.Write(content, 0, content.Length);
}
