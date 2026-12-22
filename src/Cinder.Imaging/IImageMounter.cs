using System.Runtime.InteropServices;
using Cinder.Core.Diagnostics;

namespace Cinder.Imaging;

public interface IImageMounter
{
    /// <summary>Attaches an image read-only. When this throws, nothing it attached is left behind.</summary>
    Task<MountedImage> MountReadOnlyAsync(string imagePath, CancellationToken ct = default);

    /// <summary>Detaches what <see cref="MountReadOnlyAsync"/> of this same object attached, and refuses anything else.</summary>
    Task UnmountAsync(MountedImage handle, CancellationToken ct = default);
}

/// <summary>An image this run of the program attached.</summary>
/// <param name="ImagePath">The image file.</param>
/// <param name="MountPoint">Where its first volume can be opened.</param>
/// <param name="LoopDevice">What was attached: <c>/dev/loop0</c> on Linux, <c>DiskImage:path</c> on Windows.</param>
/// <param name="MountedAt">When.</param>
public sealed record MountedImage(
    string ImagePath,
    string MountPoint,
    string LoopDevice,
    DateTimeOffset MountedAt)
{
    /// <summary>Every volume of the image, <see cref="MountPoint"/> first.</summary>
    public IReadOnlyList<string> MountPoints { get; init; } = [MountPoint];
}

public static class ImageMounterFactory
{
    public static IImageMounter ForCurrentPlatform(string? mountRoot = null)
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsImageMounter();
        }
        if (OperatingSystem.IsLinux())
        {
            return new LinuxLoopMounter(mountRoot ?? "/mnt/cinder");
        }
        throw new PlatformNotSupportedException(
            $"Image mounting is not yet implemented for {RuntimeInformation.OSDescription}.");
    }
}

/// <summary>
/// Mounts an image read-only through a loop device.
///
/// <para>The loop device is attached with <c>--read-only</c>, so nothing the kernel does on
/// top of it can reach the image file. The mount options are chosen per file system on top of
/// that, to keep the driver from even trying to replay a journal: <c>noload</c> for ext3/ext4,
/// <c>norecovery</c> for XFS and f2fs, the log-replay switches for btrfs, plain <c>ro</c> where
/// there is no such thing. When the file system cannot be identified, or a kernel rejects an
/// option, the next candidate is tried, every one of them read-only. If none works the loop
/// device is detached and the mount point removed before the failure is reported.</para>
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("linux")]
public sealed class LinuxLoopMounter : IImageMounter
{
    /// <summary>Exit code and output of one command.</summary>
    internal readonly record struct CommandResult(int ExitCode, string StdOut, string StdErr);

    /// <summary>Runs a command to completion.</summary>
    internal delegate Task<CommandResult> CommandRunner(string file, IReadOnlyList<string> args, CancellationToken ct);

    /// <summary>Appended to every candidate: nothing on evidence is executed or trusted.</summary>
    private const string Hardening = ",noexec,nosuid,nodev";

    private readonly string _mountRoot;
    private readonly CommandRunner _run;
    private readonly List<MountedImage> _attached = [];

    public LinuxLoopMounter(string mountRoot)
        : this(mountRoot, RunProcessAsync)
    {
    }

    /// <summary>Test seam: commands go to <paramref name="run"/> instead of real processes.</summary>
    internal LinuxLoopMounter(string mountRoot, CommandRunner run)
    {
        _mountRoot = mountRoot;
        _run = run ?? throw new ArgumentNullException(nameof(run));
    }

    public async Task<MountedImage> MountReadOnlyAsync(string imagePath, CancellationToken ct = default)
    {
        if (EvidenceOpener.IsEwf(imagePath) || EvidenceOpener.IsAff4(imagePath) || EvidenceOpener.VirtualDiskKind(imagePath) is not null || EvidenceOpener.UnsupportedImageKind(imagePath) is not null)
        {
            throw new NotSupportedException("Linux can only mount raw images here. Convert the image to raw first, or open it with the Filesystem tool, which reads E01, AFF4, VHD and VHDX directly.");
        }
        // SECURITY: arguments are passed individually via ArgumentList so neither imagePath nor
        // mountPoint can break out of their slot via shell metacharacters or embedded quotes.
        var attach = await _run("losetup", ["--read-only", "--find", "--show", imagePath], ct).ConfigureAwait(false);
        if (attach.ExitCode != 0)
        {
            throw new InvalidOperationException(Describe("losetup", attach));
        }
        var loop = attach.StdOut.Trim();
        if (string.IsNullOrEmpty(loop))
        {
            throw new InvalidOperationException("losetup did not return a loop device.");
        }

        // From here on the loop device exists and is ours to release on every way out.
        string? mountPoint = null;
        try
        {
            Directory.CreateDirectory(_mountRoot);
            mountPoint = Path.Combine(_mountRoot, $"img-{Guid.NewGuid():N}");
            Directory.CreateDirectory(mountPoint);

            var fileSystem = await DetectFileSystemAsync(loop, ct).ConfigureAwait(false);
            CommandResult last = default;
            foreach (var options in ReadOnlyOptionsFor(fileSystem))
            {
                last = await _run("mount", ["-o", options, loop, mountPoint], ct).ConfigureAwait(false);
                if (last.ExitCode == 0)
                {
                    var mounted = new MountedImage(imagePath, mountPoint, loop, DateTimeOffset.UtcNow);
                    _attached.Add(mounted);
                    return mounted;
                }
            }
            throw new InvalidOperationException(
                $"Could not mount {loop} read-only (file system: {fileSystem ?? "not identified"}). {Describe("mount", last)}");
        }
        catch
        {
            // Cleanup must happen even when the caller's token is what stopped us.
            try { await _run("losetup", ["-d", loop], CancellationToken.None).ConfigureAwait(false); } catch { }
            if (mountPoint is not null)
            {
                try { Directory.Delete(mountPoint, recursive: false); } catch { }
            }
            throw;
        }
    }

    public async Task UnmountAsync(MountedImage handle, CancellationToken ct = default)
    {
        if (!_attached.Contains(handle))
        {
            throw new InvalidOperationException($"{handle.MountPoint} was not mounted by this run of Cinder and is left alone.");
        }
        var unmount = await _run("umount", [handle.MountPoint], ct).ConfigureAwait(false);
        if (unmount.ExitCode != 0)
        {
            // Somebody may have unmounted it already. The loop device can have been given to
            // another image since, so it is only released while it still holds this one.
            var mounted = await _run("findmnt", ["-n", handle.MountPoint], ct).ConfigureAwait(false);
            if (mounted.ExitCode != 1)
            {
                throw new InvalidOperationException(Describe("umount", unmount));
            }
            var backing = await _run("losetup", ["-n", "-O", "BACK-FILE", handle.LoopDevice], ct).ConfigureAwait(false);
            if (backing.ExitCode != 0 || backing.StdOut.Trim() != Path.GetFullPath(handle.ImagePath))
            {
                _attached.Remove(handle);
                try { Directory.Delete(handle.MountPoint, recursive: false); } catch { }
                return;
            }
        }
        var detach = await _run("losetup", ["-d", handle.LoopDevice], ct).ConfigureAwait(false);
        _attached.Remove(handle);
        try { Directory.Delete(handle.MountPoint, recursive: false); } catch { }
        if (detach.ExitCode != 0)
        {
            throw new InvalidOperationException(Describe("losetup -d", detach));
        }
    }

    /// <summary>The file system on the device as <c>blkid</c> names it, lower-case; null when it cannot tell.</summary>
    private async Task<string?> DetectFileSystemAsync(string device, CancellationToken ct)
    {
        try
        {
            var probe = await _run("blkid", ["-o", "value", "-s", "TYPE", device], ct).ConfigureAwait(false);
            var type = probe.StdOut.Trim().ToLowerInvariant();
            return probe.ExitCode == 0 && type.Length > 0 ? type : null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;   // blkid missing: fall back to trying the candidates in turn
        }
    }

    /// <summary>
    /// Mount option strings to try, in order, for a file system. Every one is read-only; the
    /// earlier ones also tell the driver not to replay its journal. A later, plainer candidate
    /// is still safe to fall back to, because the loop device underneath is itself read-only.
    /// </summary>
    internal static IReadOnlyList<string> ReadOnlyOptionsFor(string? fileSystem)
    {
        string[] candidates = fileSystem switch
        {
            "ext3" or "ext4" => ["ro,noload", "ro"],
            "xfs" or "f2fs" => ["ro,norecovery", "ro"],
            "btrfs" => ["ro,rescue=nologreplay", "ro,nologreplay", "ro,norecovery", "ro"],
            "ext2" or "ntfs" or "ntfs3" or "vfat" or "msdos" or "exfat" or "iso9660" or "udf"
                or "hfs" or "hfsplus" or "squashfs" => ["ro"],
            // Not identified, or something this list does not know: try the journal switches
            // the common file systems accept, then plain read-only.
            _ => ["ro,noload", "ro,norecovery", "ro"],
        };
        return [.. candidates.Select(c => c + Hardening)];
    }

    private static string Describe(string command, CommandResult result)
    {
        var detail = result.StdErr.Trim();
        return detail.Length == 0 ? $"{command}: exit {result.ExitCode}" : $"{command}: exit {result.ExitCode}: {detail}";
    }

    private static async Task<CommandResult> RunProcessAsync(string file, IReadOnlyList<string> args, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ExecutableResolver.ResolveRequired(file))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }
        using var p = new System.Diagnostics.Process { StartInfo = psi };
        p.Start();
        // Both pipes are drained together; reading only one can block the child on the other.
        var stderr = p.StandardError.ReadToEndAsync(ct);
        var stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        return new CommandResult(p.ExitCode, stdout, errors);
    }
}

/// <summary>
/// Attaches VHD, VHDX and ISO images through <c>Mount-DiskImage</c>, read-only.
///
/// <para>Only what this object attached is ever detached. An image that was already attached,
/// perhaps read-write and in use by another program, is refused and left as it is; one that
/// this object attached is detached again on every way out that does not return it.</para>
/// </summary>
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
public sealed class WindowsImageMounter : IImageMounter
{
    /// <summary>Runs a fixed script that reads the image path from the environment.</summary>
    internal delegate Task<string> ScriptRunner(string script, string imagePath, CancellationToken ct);

    private const string AttachedPrefix = "DiskImage:";

    internal const string AttachScript =
        "$ErrorActionPreference = 'Stop'; $p = $env:" + ImagePathVariable + "; " +
        "if ((Get-DiskImage -ImagePath $p).Attached) { 'already attached'; exit 0 }; " +
        "Mount-DiskImage -ImagePath $p -Access ReadOnly | Out-Null; 'attached'";

    /// <summary>Volumes appear a moment after the disk does, hence the wait. An ISO has no partitions to ask for.</summary>
    internal const string DescribeScript =
        "$ErrorActionPreference = 'Stop'; $p = $env:" + ImagePathVariable + "; " +
        "$i = Get-DiskImage -ImagePath $p; $iso = \"$($i.StorageType)\" -in '1', 'ISO'; $v = @(); " +
        "for ($n = 0; $n -lt 20 -and $v.Count -eq 0; $n++) { " +
        "if ($n) { Start-Sleep -Milliseconds 250 }; " +
        "if ($iso) { $v = @($i | Get-Volume -ErrorAction SilentlyContinue) } " +
        "else { $v = @(Get-Partition -DiskNumber $i.Number -ErrorAction SilentlyContinue | Get-Volume -ErrorAction SilentlyContinue) } }; " +
        "'readonly ' + ($iso -or (Get-Disk -Number $i.Number).IsReadOnly); " +
        "foreach ($x in $v) { 'volume ' + $x.DriveLetter + '|' + $x.Path }";

    internal const string DetachScript =
        "$ErrorActionPreference = 'Stop'; $p = $env:" + ImagePathVariable + "; " +
        "if ((Get-DiskImage -ImagePath $p).Attached) { Dismount-DiskImage -ImagePath $p | Out-Null }";

    private readonly ScriptRunner _run;
    private readonly List<MountedImage> _attached = [];

    public WindowsImageMounter()
        : this(RunPowerShellAsync)
    {
    }

    /// <summary>Test seam: scripts go to <paramref name="run"/>.</summary>
    internal WindowsImageMounter(ScriptRunner run)
    {
        _run = run;
    }

    public async Task<MountedImage> MountReadOnlyAsync(string imagePath, CancellationToken ct = default)
    {
        // SECURITY: the image path is never part of the PowerShell command text. It travels in
        // an environment variable of the child process and the fixed command reads it back as
        // a string value, so nothing in a file name can be parsed as script.
        if (Path.GetExtension(imagePath).ToLowerInvariant() is not (".vhd" or ".vhdx" or ".iso" or ".img"))
        {
            throw new NotSupportedException(
                "Windows can only mount VHD, VHDX and ISO images. Convert the image to VHDX first, or open it with the Filesystem tool, which reads E01, AFF4 and raw images directly.");
        }

        ct.ThrowIfCancellationRequested();
        // Not cancellable: stopped half way, nobody could tell whether the image is attached,
        // or by whom.
        var answer = (await _run(AttachScript, imagePath, CancellationToken.None).ConfigureAwait(false)).Trim();
        if (answer != "attached")
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(imagePath)} is already attached to this computer, by another program or an earlier run, and may be writable. " +
                "It was left as it is. Eject it in Explorer first, then mount it here.");
        }

        try
        {
            var lines = (await _run(DescribeScript, imagePath, ct).ConfigureAwait(false))
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (!lines.Contains("readonly True", StringComparer.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Windows attached the image but does not report it as read-only. It was detached again.");
            }
            var volumes = lines.Where(l => l.StartsWith("volume ", StringComparison.Ordinal))
                .Select(l => l["volume ".Length..].Split('|', 2))
                .Select(f => (Letter: f[0].Trim('\0', ' '), Path: f.Length > 1 ? f[1] : ""))
                .Where(v => v.Letter.Length + v.Path.Length > 0)
                .OrderByDescending(v => v.Letter.Length)
                .Select(v => v.Letter.Length > 0 ? v.Letter + @":\" : v.Path)
                .ToList();
            if (volumes.Count == 0)
            {
                throw new InvalidOperationException("Windows found no volume in the image that it can open. It was detached again.");
            }
            var mounted = new MountedImage(imagePath, volumes[0], AttachedPrefix + imagePath, DateTimeOffset.UtcNow) { MountPoints = volumes };
            _attached.Add(mounted);
            return mounted;
        }
        catch (Exception ex)
        {
            try
            {
                await _run(DetachScript, imagePath, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception detach) when (detach is not OutOfMemoryException)
            {
                throw new InvalidOperationException(
                    $"{ex.Message} Detaching it failed too ({detach.Message}), so {Path.GetFileName(imagePath)} is STILL ATTACHED. Eject it in Explorer.", ex);
            }
            throw;
        }
    }

    public async Task UnmountAsync(MountedImage handle, CancellationToken ct = default)
    {
        if (!_attached.Contains(handle))
        {
            throw new InvalidOperationException($"{handle.MountPoint} was not mounted by this run of Cinder and is left alone.");
        }
        await _run(DetachScript, handle.LoopDevice[AttachedPrefix.Length..], ct).ConfigureAwait(false);
        _attached.Remove(handle);
    }

    /// <summary>Environment variable that carries the image path to the PowerShell child.</summary>
    internal const string ImagePathVariable = "CINDER_IMAGE_PATH";

    /// <summary>
    /// Start info for a fixed PowerShell command that needs one image path. The command is a
    /// compile-time string; the path is put in the child's environment as
    /// <see cref="ImagePathVariable"/>, where PowerShell reads it as data.
    ///
    /// <para>It is deliberately not passed on the command line. Everything that follows
    /// <c>-Command</c> is joined into the command text and parsed as script, so an argument
    /// placed there never reaches <c>$args</c>, and a crafted file name would be executed.</para>
    /// </summary>
    internal static System.Diagnostics.ProcessStartInfo BuildPowerShell(string command, string imagePath)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(ExecutableResolver.ResolveRequired("powershell.exe"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,   // closed at once: nothing may wait for an answer
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-NonInteractive");
        psi.ArgumentList.Add("-Command");
        psi.ArgumentList.Add(command);
        psi.Environment[ImagePathVariable] = imagePath;
        return psi;
    }

    internal static async Task<string> RunPowerShellAsync(string command, string imagePath, CancellationToken ct)
    {
        using var p = new System.Diagnostics.Process { StartInfo = BuildPowerShell(command, imagePath) };
        p.Start();
        p.StandardInput.Close();
        // Both pipes are drained together; reading only one can block the child on the other.
        var stderr = p.StandardError.ReadToEndAsync(ct);
        var stdout = await p.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        await p.WaitForExitAsync(ct).ConfigureAwait(false);
        if (p.ExitCode != 0)
        {
            var detail = errors.Trim();
            throw new InvalidOperationException(detail.Length == 0
                ? $"powershell: exit {p.ExitCode}"
                : $"powershell: exit {p.ExitCode}: {detail}");
        }
        return stdout;
    }
}
