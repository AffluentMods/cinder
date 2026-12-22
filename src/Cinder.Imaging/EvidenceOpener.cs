using Cinder.Imaging.Ewf;

namespace Cinder.Imaging;

/// <summary>
/// One-shot opener for any evidence file Cinder might ingest. Auto-detects EWF (.E01)
/// containers and returns a transparent <see cref="EwfStream"/> over the raw disk, and AFF4,
/// VHD and VHDX the same way; for every other path it returns a plain read-only <see cref="FileStream"/>.
///
/// Use this from any tool that wants "give me bytes" without caring whether the user
/// dropped a raw .dd, an .E01, or anything else file-shaped. The carver, YARA scanner,
/// imager-verify, and signature scanner all consume the result the same way.
/// </summary>
public static class EvidenceOpener
{
    /// <summary>
    /// Opens <paramref name="path"/> as a read-only seekable stream. Caller owns the
    /// returned stream - dispose it (or wrap in <c>using</c>) when finished.
    /// </summary>
    public static Stream Open(string path)
    {
        // Sniff first 8 bytes; if EVF magic, hand back the EWF-backed Stream.
        // Otherwise it's a raw file - return a FileStream so callers see byte-for-byte.
        var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (IsAff4Magic(fs))
            {
                fs.Dispose();
                return Aff4.Aff4Reader.Open(path).OpenOwningStream();
            }
            var vd = VirtualDiskKind(fs);
            if (vd is not null)
            {
                // VHD / VHDX: hand back the disk contents, not the container bytes, so hashes,
                // carving and filesystem parsing see the same media a mount would.
                DiscUtils.VirtualDisk disk = vd == "vhdx"
                    ? new DiscUtils.Vhdx.Disk(fs, DiscUtils.Streams.Ownership.Dispose)
                    : new DiscUtils.Vhd.Disk(fs, DiscUtils.Streams.Ownership.Dispose);
                try
                {
                    return new VirtualDiskDisposingStream(disk);
                }
                catch
                {
                    disk.Dispose();
                    throw;
                }
            }
            if (IsEwfMagic(fs))
            {
                // EwfReader.Open() globs sibling segments; we need to use that path so
                // multi-segment chains work even when the caller hands us only the .E01.
                fs.Dispose();
                var reader = EwfReader.Open(path);
                return new EwfDisposingStream(reader);
            }
            return fs;
        }
        catch
        {
            // Whatever went wrong while working out what the file is - a container with the
            // right magic and a broken structure throws from deep inside its parser - the
            // sniffing handle must not outlive the call: it would keep the evidence file locked
            // until the finalizer got round to it.
            fs.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens <paramref name="path"/> as a disk: like <see cref="Open"/>, except that a file
    /// which is plainly a disk image Cinder cannot decode is refused instead of being handed
    /// over as raw bytes, and a raw image split into <c>.001</c>, <c>.002</c>, ... is joined.
    ///
    /// <para>Use this wherever the result is said to be the media: imaging, verifying,
    /// converting, reading a file system. Use <see cref="Open"/> to search or hash arbitrary
    /// files, where the bytes of an unknown container are still worth looking at.</para>
    /// </summary>
    /// <exception cref="UnsupportedImageException">The file is an image in a format Cinder does not read.</exception>
    /// <exception cref="InvalidDataException">The file is a later piece of a split image, or the pieces do not fit together.</exception>
    public static Stream OpenDisk(string path)
    {
        if (UnsupportedImageKind(path) is { } kind)
        {
            throw new UnsupportedImageException(kind,
                $"{Path.GetFileName(path)} is {kind}, which Cinder cannot read as a disk. Its bytes are not the disk's contents, " +
                "so nothing was done with it. Export it as E01, raw or VHDX with the tool that made it and use that.");
        }
        if (MissingSignature(path) is { } expected)
        {
            throw new InvalidDataException(
                $"{Path.GetFileName(path)} is named like {expected} but does not start like one. It is damaged, or it has the wrong name. " +
                "Its bytes were not taken for the contents of a disk.");
        }
        var pieces = SplitRawStream.Discover(path);
        return pieces.Count > 1 ? SplitRawStream.Open(pieces) : Open(path);
    }

    /// <summary>
    /// Every file <see cref="OpenDisk"/> would read for this path: the whole E01 chain, every
    /// piece of a split raw image, or the file itself.
    /// </summary>
    public static IReadOnlyList<string> FilesOf(string path)
    {
        if (IsEwf(path))
        {
            return EwfReader.DiscoverSegments(path);
        }
        try
        {
            return SplitRawStream.Discover(path);
        }
        catch (InvalidDataException)
        {
            return [Path.GetFullPath(path)];
        }
    }

    /// <summary>
    /// What a disk image Cinder has no reader for is ("a VMDK virtual disk"), or null when the
    /// file is not one. Told by its signature, never by its name.
    /// </summary>
    public static string? UnsupportedImageKind(string path)
    {
        Span<byte> head = stackalloc byte[72];
        int n;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            n = fs.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;   // opening it properly will say what is wrong
        }
        head = head[..n];
        if (head.StartsWith((ReadOnlySpan<byte>)[0x45, 0x56, 0x46, 0x32, 0x0D, 0x0A, 0x81, 0x00])) return "an EnCase 7 Ex01 image";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x4C, 0x45, 0x46, 0x32, 0x0D, 0x0A, 0x81, 0x00])) return "an EnCase 7 Lx01 logical evidence file";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x4C, 0x56, 0x46, 0x09, 0x0D, 0x0A, 0xFF, 0x00])) return "an EnCase L01 logical evidence file";
        if (head.StartsWith((ReadOnlySpan<byte>)[0x51, 0x46, 0x49, 0xFB])) return "a QCOW virtual disk";
        if (head.StartsWith("KDMV"u8) || head.StartsWith("COWD"u8) || head.StartsWith("# Disk DescriptorFile"u8)) return "a VMDK virtual disk";
        if (n >= 68 && head[64..68].SequenceEqual((ReadOnlySpan<byte>)[0x7F, 0x10, 0xDA, 0xBE])) return "a VirtualBox VDI virtual disk";
        return null;
    }

    /// <summary>
    /// What a file claims to be by its name while its contents say otherwise, or null. A damaged
    /// first sector must not turn a container into "a raw image" of its own structure.
    /// </summary>
    private static string? MissingSignature(string path)
    {
        if (!File.Exists(path))
        {
            return null;   // opening it properly will say what is wrong
        }
        return Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".e01" when !IsEwf(path) => "an E01 image",
            ".vhd" or ".vhdx" when VirtualDiskKind(path) is null => "a virtual disk",
            ".aff4" or ".af4" when !IsAff4(path) => "an AFF4 image",
            _ => null,
        };
    }

    /// <summary>True for an AFF4 container (a ZIP volume with a <c>container.description</c>).</summary>
    public static bool IsAff4(string path) => Aff4.Aff4Reader.IsAff4(path);

    /// <summary>"vhd", "vhdx", or null. Detected by magic, not extension, so a renamed file still opens as a disk.</summary>
    public static string? VirtualDiskKind(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return VirtualDiskKind(fs);
        }
        catch { return null; }
    }

    private static string? VirtualDiskKind(FileStream s)
    {
        var save = s.Position;
        try
        {
            if (s.Length < 512)
            {
                return null;
            }
            Span<byte> head = stackalloc byte[8];
            s.Position = 0;
            if (s.Read(head) == 8)
            {
                if (head.SequenceEqual("vhdxfile"u8)) return "vhdx";
                if (head.SequenceEqual("conectix"u8)) return "vhd";     // dynamic / differencing: footer copy up front
            }
            // Fixed VHD: only the trailing footer carries the cookie.
            s.Position = s.Length - 512;
            if (s.Read(head) == 8 && head.SequenceEqual("conectix"u8))
            {
                return "vhd";
            }
            return null;
        }
        catch (IOException) { return null; }
        finally
        {
            s.Position = save;
        }
    }

    /// <summary>Content stream of a virtual disk that tears the disk (and its file) down on dispose.</summary>
    private sealed class VirtualDiskDisposingStream(DiscUtils.VirtualDisk disk) : Stream
    {
        private readonly Stream _inner = disk.Content;

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                disk.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    private static bool IsAff4Magic(FileStream s)
    {
        var save = s.Position;
        try
        {
            s.Position = 0;
            Span<byte> head = stackalloc byte[4];
            if (s.Read(head) < 4 || head[0] != 'P' || head[1] != 'K' || head[2] != 3 || head[3] != 4)
            {
                return false;
            }
            s.Position = 0;
            using var zip = new System.IO.Compression.ZipArchive(s, System.IO.Compression.ZipArchiveMode.Read, leaveOpen: true);
            return zip.GetEntry("container.description") is not null || zip.GetEntry("information.turtle") is not null;
        }
        catch (InvalidDataException) { return false; }
        finally
        {
            s.Position = save;
        }
    }

    public static bool IsEwf(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return IsEwfMagic(fs);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsEwfMagic(Stream s)
    {
        if (s.Length < 8) return false;
        var save = s.Position;
        try
        {
            s.Position = 0;
            Span<byte> head = stackalloc byte[8];
            int filled = 0;
            while (filled < 8)
            {
                int r = s.Read(head[filled..]);
                if (r <= 0) break;
                filled += r;
            }
            return filled == 8 && head.SequenceEqual(EwfReader.Magic);
        }
        finally
        {
            s.Position = save;
        }
    }

    /// <summary>
    /// EwfStream alone doesn't own the underlying <see cref="EwfReader"/> - wrap it so
    /// the caller's `using` properly tears down both the stream and the open segment files.
    /// </summary>
    private sealed class EwfDisposingStream : Stream, IEvidenceDamageSource, IUnreadableRangeSource
    {
        private readonly EwfReader _owner;
        private readonly Stream _inner;

        public IReadOnlyList<int> DamagedChunks => _owner.DamagedChunks;
        public IReadOnlyList<UnreadableRange> UnreadableRanges => ((IUnreadableRangeSource)_inner).UnreadableRanges;

        public EwfDisposingStream(EwfReader owner)
        {
            _owner = owner;
            _inner = owner.OpenStream();
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _inner.Dispose();
                _owner.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
