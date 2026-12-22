using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Cinder.Imaging;

/// <summary>
/// Disk facts from <c>/sys</c>, <c>/proc</c> and udev's records. Reading them needs no rights
/// and touches no disk. The root folder is a parameter so tests can bring their own.
/// </summary>
internal sealed class LinuxDisks(string root = "/") : IDiskLayout
{
    private const int SysfsUnit = 512;   // sizes in /sys are in 512-byte units whatever the disk's sector size

    private string At(string path) => Path.Combine(root, path);

    public IReadOnlyList<BlockDevice> List()
    {
        if (!Directory.Exists(At("sys/block")))
        {
            return [];
        }
        var system = OfFile("/x") ?? [];
        return [.. Directory.EnumerateFileSystemEntries(At("sys/block"))
            .Select(p => Path.GetFileName(p)!)
            // Loop devices, RAM disks and mapped volumes are not disks; a disk has a device.
            .Where(n => Directory.Exists(At($"sys/block/{n}/device")))
            .Order(StringComparer.Ordinal)
            .Select(n => Read(n, "/dev/" + n) with { IsSystemDisk = system.Any(e => e.Disk == n) })];
    }

    public BlockDevice? Describe(string devicePath)
    {
        var name = NameOf(devicePath);
        if (!Directory.Exists(At("sys/class/block/" + name)))
        {
            return null;
        }
        // Model and serial belong to the disk; a partition is described by the disk it is on.
        var disk = Extents(name, 0) is [var only] ? only.Disk : name;
        var whole = Read(disk, devicePath);
        return disk == name ? whole : whole with { SizeBytes = Number($"sys/class/block/{name}/size") * SysfsUnit };
    }

    private BlockDevice Read(string name, string path)
    {
        var dir = "sys/class/block/" + name;
        var model = string.Join(' ', new[] { Text(dir + "/device/vendor"), Text(dir + "/device/model") }
            .Where(t => t is not null and not "ATA"));   // libata reports the literal vendor "ATA" for every SATA disk
        var udev = Udev(Text(dir + "/dev"));
        return new BlockDevice(path,
            model.Length == 0 ? null : model,
            Text(dir + "/device/serial") ?? udev.GetValueOrDefault("ID_SERIAL_SHORT"),
            Number(dir + "/size") is > 0 and var size ? size * SysfsUnit : null,
            (int?)Number(dir + "/queue/logical_block_size"),
            (int?)Number(dir + "/queue/physical_block_size"),
            name.StartsWith("nvme", StringComparison.Ordinal) ? "NVMe" : udev.GetValueOrDefault("ID_BUS")?.ToUpperInvariant(),
            Number(dir + "/removable") is { } removable ? removable != 0 : null,
            Number(dir + "/ro") is { } ro ? ro != 0 : null);
    }

    private Dictionary<string, string> Udev(string? majorMinor)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        if (majorMinor is null)
        {
            return found;
        }
        foreach (var line in (Text("run/udev/data/b" + majorMinor) ?? "").Split('\n'))
        {
            var eq = line.IndexOf('=', StringComparison.Ordinal);
            if (line.StartsWith("E:", StringComparison.Ordinal) && eq > 2)
            {
                found[line[2..eq]] = line[(eq + 1)..].Trim();
            }
        }
        return found;
    }

    public IReadOnlyList<DiskExtent>? OfDevice(string devicePath)
    {
        var name = NameOf(devicePath);
        return Directory.Exists(At("sys/class/block/" + name)) ? Extents(name, 0) : null;
    }

    public IReadOnlyList<DiskExtent>? OfFile(string filePath)
    {
        var folder = OutputGuard.Canonical(Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? "/");
        var (best, device, source) = ("", "", "");
        foreach (var line in (Text("proc/self/mountinfo") ?? "").Split('\n'))
        {
            // id parent major:minor root mountpoint options [tags] - fstype source superoptions
            var f = line.Split(' ');
            var dash = Array.IndexOf(f, "-");
            if (f.Length < 7 || dash < 0 || dash + 2 >= f.Length)
            {
                continue;
            }
            var mount = Unescape(f[4]);
            var inside = mount == "/" || folder == mount || folder.StartsWith(mount + "/", StringComparison.Ordinal);
            if (inside && mount.Length >= best.Length)   // a later mount on the same point hides the earlier one
            {
                (best, device, source) = (mount, f[2], Unescape(f[dash + 2]));
            }
        }
        if (best.Length == 0)
        {
            return null;
        }
        var bySysfs = At("sys/dev/block/" + device);
        var name = Directory.Exists(bySysfs) ? Path.GetFileName(Resolve(bySysfs))
            // btrfs and other multi-device file systems report a made-up number; their source is real.
            : source.StartsWith("/dev/", StringComparison.Ordinal) ? NameOf(source) : null;
        return name is null || !Directory.Exists(At("sys/class/block/" + name)) ? null : Extents(name, 0);
    }

    /// <summary>The physical disks behind a block device: a partition's place on its disk, or what a mapped volume is made of.</summary>
    private List<DiskExtent> Extents(string name, int depth)
    {
        var dir = At("sys/class/block/" + name);
        if (File.Exists(dir + "/partition"))
        {
            var disk = Path.GetFileName(Path.GetDirectoryName(Resolve(dir)))!;
            return [new DiskExtent(disk, (Number($"sys/class/block/{name}/start") ?? 0) * SysfsUnit,
                (Number($"sys/class/block/{name}/size") ?? long.MaxValue / SysfsUnit) * SysfsUnit)];
        }
        if (depth < 16 && Directory.Exists(dir + "/slaves"))
        {
            var parts = Directory.EnumerateFileSystemEntries(dir + "/slaves").SelectMany(s => Extents(Path.GetFileName(s), depth + 1)).ToList();
            if (parts.Count > 0)
            {
                return parts;
            }
        }
        return [new DiskExtent(name, 0, long.MaxValue)];
    }

    /// <summary>A value that is the same for two names of one file (hard links included), or null when it cannot be read.</summary>
    internal static string? FileIdentity(string path)
    {
        // struct statx is laid out the same on every architecture: inode at 32, device at 136.
        const int CurrentFolder = -100;
        const uint Inode = 0x100;
        var info = new byte[256];
        try
        {
            return StatX(CurrentFolder, Encoding.UTF8.GetBytes(path + "\0"), 0, Inode, info) == 0
                ? $"{BitConverter.ToUInt64(info, 136):X}:{BitConverter.ToUInt64(info, 32):X}"
                : null;
        }
        catch (EntryPointNotFoundException)
        {
            return null;
        }
    }

    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int StatX(int folder, byte[] path, int flags, uint mask, [Out] byte[] info);

    private static string Resolve(string link) => new DirectoryInfo(link).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? link;

    private static string NameOf(string devicePath)
    {
        string? target = null;
        try
        {
            target = File.ResolveLinkTarget(devicePath, returnFinalTarget: true)?.FullName;
        }
        catch (IOException) { }
        // Partitions of cciss-style controllers have a slash in their name, written as ! in /sys.
        var path = target ?? devicePath;
        return path.StartsWith("/dev/", StringComparison.Ordinal) ? path[5..].Replace('/', '!') : Path.GetFileName(path);
    }

    /// <summary>mountinfo writes a space as \040, and tab, newline and backslash the same way.</summary>
    internal static string Unescape(string s)
    {
        var raw = Encoding.UTF8.GetBytes(s);
        var bytes = new List<byte>(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && i + 3 < raw.Length && raw.AsSpan(i + 1, 3).IndexOfAnyExceptInRange((byte)'0', (byte)'7') < 0)
            {
                bytes.Add((byte)((raw[i + 1] - '0') * 64 + (raw[i + 2] - '0') * 8 + (raw[i + 3] - '0')));
                i += 3;
            }
            else
            {
                bytes.Add(raw[i]);
            }
        }
        return Encoding.UTF8.GetString([.. bytes]);
    }

    private string? Text(string path)
    {
        try
        {
            var text = File.ReadAllText(At(path)).Trim();
            return text.Length == 0 ? null : text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private long? Number(string path) =>
        long.TryParse(Text(path), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
}
