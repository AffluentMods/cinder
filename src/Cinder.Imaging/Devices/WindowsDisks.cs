using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Cinder.Imaging;

/// <summary>
/// Disk queries through DeviceIoControl. Descriptions open the device with no access rights at
/// all, which is enough for these codes, needs no administrator, and cannot read or write.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsDisks : IDiskLayout
{
    private const uint QueryProperty = 0x002D1400;
    private const uint DriveGeometryEx = 0x000700A0;
    private const uint DiskLengthInfo = 0x0007405C;
    private const uint DiskIsWritable = 0x00070024;
    private const uint VolumeDiskExtents = 0x00560000;
    private const uint DeviceNumber = 0x002D1080;
    private const uint AllowExtendedDasdIo = 0x00090083;
    private const int ErrorWriteProtect = 19;
    private const int MaxDisks = 128;
    private const string PhysicalDrive = @"\\.\PhysicalDrive";

    public static IReadOnlyList<BlockDevice> List()
    {
        var system = new WindowsDisks().OfFile(Path.Combine(Environment.SystemDirectory, "x")) ?? [];
        var found = new List<BlockDevice>();
        for (uint n = 0; n < MaxDisks; n++)
        {
            if (Describe(PhysicalDrive + n.ToString(CultureInfo.InvariantCulture)) is { } device)
            {
                var name = DiskName(n);
                found.Add(device with { IsSystemDisk = system.Any(e => e.Disk == name) });
            }
        }
        return found;
    }

    public static BlockDevice? Describe(string path)
    {
        using var h = OpenForQuery(path);
        if (h is null)
        {
            return null;
        }
        var (model, serial, bus, removable) = ParseDescriptor(Ask(h, QueryProperty, new byte[12], 1024));
        var (size, logical) = ParseGeometry(Ask(h, DriveGeometryEx, null, 256));
        var alignment = Ask(h, QueryProperty, [6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], 64);
        int? physical = alignment.Length >= 24 && BitConverter.ToInt32(alignment, 20) is > 0 and var unit ? unit : null;

        bool? readOnly = DeviceIoControl(h, DiskIsWritable, null, 0, null, 0, out _, IntPtr.Zero) ? false
            : Marshal.GetLastPInvokeError() == ErrorWriteProtect ? true : null;
        return new BlockDevice(path, model, serial, size, logical, physical, bus, removable, readOnly);
    }

    /// <summary>Reads a DISK_GEOMETRY_EX.</summary>
    internal static (long? Size, int? SectorSize) ParseGeometry(byte[] d) =>
        d.Length < 32 ? default : (
            BitConverter.ToInt64(d, 24) is > 0 and var size ? size : null,
            BitConverter.ToInt32(d, 20) is > 0 and var sector ? sector : null);

    /// <summary>Reads a STORAGE_DEVICE_DESCRIPTOR: offsets to strings inside the same buffer.</summary>
    internal static (string? Model, string? Serial, string? Bus, bool? Removable) ParseDescriptor(byte[] d)
    {
        if (d.Length < 32)
        {
            return default;
        }
        string? Text(int at)
        {
            var offset = BitConverter.ToUInt32(d, at);
            if (offset == 0 || offset >= d.Length)
            {
                return null;
            }
            var span = d.AsSpan((int)offset);
            var end = span.IndexOf((byte)0);
            var text = Encoding.ASCII.GetString(end < 0 ? span : span[..end]).Trim();
            return text.Length == 0 ? null : text;
        }
        var model = string.Join(' ', new[] { Text(12), Text(16) }.Where(t => t is not null));
        var bus = BitConverter.ToInt32(d, 28) switch
        {
            1 => "SCSI",
            2 => "ATAPI",
            3 => "ATA",
            4 => "FireWire",
            6 => "Fibre Channel",
            7 => "USB",
            8 => "RAID",
            9 => "iSCSI",
            10 => "SAS",
            11 => "SATA",
            12 => "SD",
            13 => "MMC",
            14 or 15 => "Virtual",
            16 => "Storage Spaces",
            17 => "NVMe",
            _ => null,
        };
        return (model.Length == 0 ? null : model, Text(24), bus, d[10] != 0);
    }

    public IReadOnlyList<DiskExtent>? OfDevice(string devicePath)
    {
        if (devicePath.StartsWith(PhysicalDrive, StringComparison.OrdinalIgnoreCase) &&
            uint.TryParse(devicePath.AsSpan(PhysicalDrive.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            return [new DiskExtent(DiskName(number), 0, long.MaxValue)];
        }
        using var h = OpenForQuery(devicePath.TrimEnd('\\'));
        if (h is null)
        {
            return null;
        }
        var extents = ParseExtents(Ask(h, VolumeDiskExtents, null, 8 + 24 * 64));
        if (extents.Count > 0)
        {
            return extents;
        }
        var device = Ask(h, DeviceNumber, null, 12);
        return device.Length >= 8 ? [new DiskExtent(DiskName(BitConverter.ToUInt32(device, 4)), 0, long.MaxValue)] : null;
    }

    public IReadOnlyList<DiskExtent>? OfFile(string filePath)
    {
        // Ask an existing folder which volume it is really on: that sees through junctions,
        // substituted drive letters and mount points, which the text of the path does not.
        var folder = Path.GetDirectoryName(Path.GetFullPath(filePath));
        while (folder is not null && !Directory.Exists(folder))
        {
            folder = Path.GetDirectoryName(folder);
        }
        if (folder is null)
        {
            return null;
        }
        using var h = CreateFileW(folder, 0, 7, IntPtr.Zero, 3, 0x0200_0000, IntPtr.Zero);
        if (h.IsInvalid)
        {
            return null;
        }
        var name = new char[1024];
        var length = GetFinalPathNameByHandleW(h, name, (uint)name.Length, 1);
        if (length == 0 || length >= name.Length)
        {
            return null;   // a network share has no volume here
        }
        var final = new string(name, 0, (int)length);
        var brace = final.IndexOf('}', StringComparison.Ordinal);
        return brace < 0 ? null : OfDevice(final[..(brace + 1)]);
    }

    /// <summary>Reads a VOLUME_DISK_EXTENTS.</summary>
    internal static List<DiskExtent> ParseExtents(byte[] d)
    {
        var found = new List<DiskExtent>();
        if (d.Length < 8)
        {
            return found;
        }
        var count = BitConverter.ToUInt32(d, 0);
        for (int i = 0; i < count && 8 + (i + 1) * 24 <= d.Length; i++)
        {
            var at = 8 + i * 24;
            found.Add(new DiskExtent(DiskName(BitConverter.ToUInt32(d, at)), BitConverter.ToInt64(d, at + 8), BitConverter.ToInt64(d, at + 16)));
        }
        return found;
    }

    private static string DiskName(uint number) => "disk " + number.ToString(CultureInfo.InvariantCulture);

    internal static long? LengthOf(SafeFileHandle handle)
    {
        var d = Ask(handle, DiskLengthInfo, null, 8);
        return d.Length == 8 && BitConverter.ToInt64(d) is > 0 and var length ? length : null;
    }

    internal static void AllowReadsToTheEnd(SafeFileHandle handle) =>
        DeviceIoControl(handle, AllowExtendedDasdIo, null, 0, null, 0, out _, IntPtr.Zero);

    /// <summary>A value that is the same for two names of one file (hard links included), or null when it cannot be read.</summary>
    internal static string? FileIdentity(string path)
    {
        using var h = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0, IntPtr.Zero);
        var id = new byte[24];
        return !h.IsInvalid && GetFileInformationByHandleEx(h, 18, id, (uint)id.Length) ? Convert.ToHexString(id) : null;
    }

    private static SafeFileHandle? OpenForQuery(string path)
    {
        var h = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (!h.IsInvalid)
        {
            return h;
        }
        h.Dispose();
        return null;
    }

    private static byte[] Ask(SafeFileHandle h, uint code, byte[]? input, int size)
    {
        var output = new byte[size];
        return DeviceIoControl(h, code, input, input?.Length ?? 0, output, size, out var got, IntPtr.Zero) ? output[..Math.Clamp(got, 0, size)] : [];
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[]? input, int inputSize, [Out] byte[]? output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, [Out] char[] path, uint size, uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, [Out] byte[] info, uint size);
}
