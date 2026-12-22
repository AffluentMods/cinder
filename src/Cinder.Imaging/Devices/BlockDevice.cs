namespace Cinder.Imaging;

/// <summary>
/// A physical disk as the system describes it. Everything but the path can be unknown: a USB
/// bridge may hide the serial, and a card reader without a card has no size.
/// </summary>
/// <param name="Path">What to open to read it: <c>\\.\PhysicalDrive1</c>, <c>/dev/sdb</c>.</param>
/// <param name="Model">Vendor and model.</param>
/// <param name="Serial">Serial number, trimmed.</param>
/// <param name="SizeBytes">Capacity.</param>
/// <param name="LogicalSectorSize">Smallest unit the disk reads.</param>
/// <param name="PhysicalSectorSize">Unit the disk stores.</param>
/// <param name="Bus">How it is attached ("USB", "SATA", "NVMe").</param>
/// <param name="Removable">Whether the medium can be taken out.</param>
/// <param name="ReadOnly">
/// Whether the system currently refuses writes to it, which is what a hardware write blocker
/// causes. True is not proof of a write blocker, and false means nothing is blocking.
/// </param>
/// <param name="IsSystemDisk">True for the disk this computer runs from.</param>
public sealed record BlockDevice(
    string Path,
    string? Model,
    string? Serial,
    long? SizeBytes,
    int? LogicalSectorSize,
    int? PhysicalSectorSize,
    string? Bus,
    bool? Removable,
    bool? ReadOnly,
    bool IsSystemDisk = false);

/// <summary>A run of bytes on one physical disk. A whole disk runs from 0 to <see cref="long.MaxValue"/>.</summary>
public readonly record struct DiskExtent(string Disk, long Start, long Length)
{
    public bool Overlaps(DiskExtent other) =>
        string.Equals(Disk, other.Disk, StringComparison.OrdinalIgnoreCase) &&
        Start < End(other) && other.Start < End(this);

    private static long End(DiskExtent e) => e.Length > long.MaxValue - e.Start ? long.MaxValue : e.Start + e.Length;
}

/// <summary>Tells which physical disks a device or a file is on. Null means that it cannot be told.</summary>
public interface IDiskLayout
{
    IReadOnlyList<DiskExtent>? OfDevice(string devicePath);

    /// <summary>The disks behind the folder a file is in or will be created in.</summary>
    IReadOnlyList<DiskExtent>? OfFile(string filePath);
}

/// <summary>
/// Lists and describes the disks of this computer. Only the system's own records are asked;
/// nothing is read from a disk, and no disk is ever opened for writing.
/// </summary>
public static class BlockDevices
{
    /// <summary>Every physical disk, in the system's order. Works without administrator rights.</summary>
    public static IReadOnlyList<BlockDevice> List()
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsDisks.List();
        }
        return OperatingSystem.IsLinux() ? new LinuxDisks().List() : [];
    }

    /// <summary>What the system knows about one device, or null when it knows nothing.</summary>
    public static BlockDevice? Describe(string devicePath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return WindowsDisks.Describe(devicePath);
            }
            return OperatingSystem.IsLinux() ? new LinuxDisks().Describe(devicePath) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static IDiskLayout Layout => OperatingSystem.IsWindows() ? new WindowsDisks()
        : OperatingSystem.IsLinux() ? new LinuxDisks()
        : new UnknownLayout();

    private sealed class UnknownLayout : IDiskLayout
    {
        public IReadOnlyList<DiskExtent>? OfDevice(string devicePath) => null;
        public IReadOnlyList<DiskExtent>? OfFile(string filePath) => null;
    }
}
