using System.Diagnostics;
using System.Runtime.Versioning;
using Cinder.Native;
using Cinder.Core.Diagnostics;

namespace Cinder.Imaging;

public static class WriteBlockerService
{
    public static IWriteBlocker ForCurrentPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsWriteBlocker();
        }
        if (OperatingSystem.IsLinux())
        {
            return new LinuxBlockdevWriteBlocker();
        }
        return new NullWriteBlocker();
    }

    /// <summary>Fallback when the host platform has no first-party write-blocker yet.</summary>
    private sealed class NullWriteBlocker : IWriteBlocker
    {
        public bool IsActive => false;
        public bool TryEngage() => false;
        public bool TryDisengage() => true;
    }
}

/// <summary>
/// Linux software write-blocker. Sets the kernel's read-only flag (<c>blockdev --setro</c>) on
/// every disk and every partition, then reads the flag back with <c>blockdev --getro</c>. Older
/// kernels keep a flag of its own for each partition, so setting only the disk would leave its
/// partitions writable.
///
/// <para>The disk this computer runs from, and the disk images are written to, are never
/// touched: they are listed in <see cref="KeptWritable"/>. A device that was read-only before is
/// left that way afterwards, because somebody else set it.</para>
///
/// <para>A device counts as protected only when the flag reads back as set.
/// <see cref="TryEngage"/> returns true, and <see cref="IsActive"/> is true, only when that
/// holds for every device; the ones it does not hold for are listed in
/// <see cref="FailedDevices"/>. A blocker that says it is engaged while a disk is still
/// writable is worse than none.</para>
///
/// <para>This stops writes that go through the kernel's block layer. Commands sent straight to
/// the drive (firmware updates, secure erase) pass it, and a disk connected later is not
/// covered until <see cref="TryEngage"/> runs again. It does not replace a hardware
/// write-blocker.</para>
/// </summary>
[SupportedOSPlatform("linux")]
public sealed class LinuxBlockdevWriteBlocker : IWriteBlocker
{
    /// <summary>Runs a command and returns its exit code and standard output.</summary>
    internal delegate (int ExitCode, string Output) CommandRunner(string file, IReadOnlyList<string> args);

    /// <summary>Folders the running system writes to. Whatever disk they are on stays writable.</summary>
    private static readonly string[] SystemFolders = ["/", "/boot", "/boot/efi", "/etc", "/home", "/tmp", "/usr", "/var"];

    private readonly CommandRunner _run;
    private readonly Func<IEnumerable<string>> _keepWritable;
    private readonly HashSet<string> _frozen = [];
    private readonly HashSet<string> _changed = [];
    private readonly List<string> _failed = [];
    private readonly SortedSet<string> _kept = new(StringComparer.Ordinal);

    /// <param name="outputFolders">Folders images are written to; their disks stay writable.</param>
    public LinuxBlockdevWriteBlocker(params string[] outputFolders)
        : this(RunProcess, () => SystemFolders.Concat(outputFolders)
            .SelectMany(f => new LinuxDisks().OfFile(Path.Combine(f, "x")) ?? []).Select(e => e.Disk))
    {
    }

    /// <summary>
    /// Test seam: the commands go to <paramref name="run"/> instead of real processes, and
    /// <paramref name="keepWritable"/> names the disks that must stay writable.
    /// </summary>
    internal LinuxBlockdevWriteBlocker(CommandRunner run, Func<IEnumerable<string>>? keepWritable = null)
    {
        _run = run ?? throw new ArgumentNullException(nameof(run));
        _keepWritable = keepWritable ?? (() => []);
    }

    public bool IsActive => _frozen.Count > 0 && _failed.Count == 0;

    /// <summary>Devices the last <see cref="TryEngage"/> could not set, or could not confirm, read-only.</summary>
    public IReadOnlyList<string> FailedDevices => _failed;

    /// <summary>Devices confirmed read-only.</summary>
    public IReadOnlyCollection<string> ProtectedDevices => _frozen;

    /// <summary>Disks that were deliberately left writable: the system's own, and the ones images go to.</summary>
    public IReadOnlyCollection<string> KeptWritable => _kept;

    public bool TryEngage()
    {
        _failed.Clear();
        _frozen.Clear();
        _kept.Clear();
        List<(string Name, string Disk)> devices;
        HashSet<string> keep;
        try
        {
            keep = [.. _keepWritable()];
            devices = ListBlockDevices();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return false;
        }

        foreach (var (name, disk) in devices)
        {
            if (keep.Contains(disk))
            {
                _kept.Add(disk);
                continue;
            }
            // SECURITY: the name comes from lsblk output. We allow-list valid device-name
            // characters before splicing it into a device path: defense in depth even
            // though blockdev runs as a separate Process invocation with ArgumentList.
            // A name that fails the check is a device left unprotected, so it is a failure.
            if (IsSafeDeviceName(name) && SetAndConfirmReadOnly(name))
            {
                _frozen.Add(name);
            }
            else
            {
                _failed.Add(name);
            }
        }
        return IsActive;
    }

    private bool IsReadOnly(string path)
    {
        var (exit, output) = _run("blockdev", ["--getro", path]);
        return exit == 0 && output.Trim() == "1";
    }

    private bool SetAndConfirmReadOnly(string device)
    {
        try
        {
            var path = "/dev/" + device;
            if (IsReadOnly(path))
            {
                return true;
            }
            if (_run("blockdev", ["--setro", path]).ExitCode != 0)
            {
                return false;
            }
            _changed.Add(device);
            return IsReadOnly(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Makes the devices this object set read-only writable again, and only those.</summary>
    public bool TryDisengage()
    {
        var ok = true;
        // A partition cannot become writable while its disk is read-only, and the shorter name is the disk's.
        foreach (var d in _changed.OrderBy(d => d.Length).ToArray())
        {
            try
            {
                if (_run("blockdev", ["--setrw", "/dev/" + d]).ExitCode == 0)
                {
                    _changed.Remove(d);
                    _frozen.Remove(d);
                }
                else
                {
                    ok = false;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                ok = false;
            }
        }
        if (ok)
        {
            _frozen.Clear();
        }
        return ok;
    }

    /// <summary>Letters, digits, dash, underscore. Linux device names are restricted to these.</summary>
    private static bool IsSafeDeviceName(string s) =>
        s.Length is > 0 and <= 64 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>
    /// Disks and partitions from <c>lsblk</c>, each with the disk it belongs to. Optical drives
    /// are not acquisition targets and <c>blockdev</c> cannot open one without a disc; loop and
    /// mapped devices are made of something that is on this list itself.
    /// </summary>
    private List<(string Name, string Disk)> ListBlockDevices()
    {
        var (exit, raw) = _run("lsblk", ["-rno", "NAME,TYPE,PKNAME"]);
        if (exit != 0)
        {
            throw new InvalidOperationException($"lsblk: exit {exit}");
        }
        var found = new List<(string, string)>();
        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts is [var name, "disk", ..])
            {
                found.Add((name, name));
            }
            else if (parts is [var partition, "part", var disk, ..])
            {
                found.Add((partition, disk));
            }
        }
        return [.. found.Distinct()];
    }

    private static (int ExitCode, string Output) RunProcess(string file, IReadOnlyList<string> args)
    {
        var psi = new ProcessStartInfo(ExecutableResolver.ResolveRequired(file))
        {
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"{file}: could not be started");
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return (p.ExitCode, output);
    }
}

/// <summary>
/// Windows software write-blocker. Not available: it needs the kernel filter driver in
/// <c>drivers/cinder-wb-windows/</c>, which has to be built with the WDK and signed before
/// Windows loads it. It never claims to protect anything. See
/// <c>LIMITATIONS.md</c>, "write-blocker-windows".
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsWriteBlocker : IWriteBlocker
{
    public bool IsActive => false;
    public bool TryEngage() => false;
    public bool TryDisengage() => true;
}
