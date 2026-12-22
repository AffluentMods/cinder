namespace Cinder.Imaging;

/// <summary>
/// Thrown before anything is written when an image would have been written over, or onto, the
/// evidence it is made from.
/// </summary>
public sealed class OutputIsSourceException(string message) : IOException(message);

/// <summary>
/// The check that stands between a wrong path and a destroyed exhibit. It compares files, not
/// names, so a link, a second drive letter or a hard link to the source is still the source.
/// </summary>
internal static class OutputGuard
{
    /// <summary>
    /// Refuses an output that is the source or lies on it. Returns what could not be checked,
    /// for the log, or null when the check was complete.
    /// </summary>
    public static string? Check(ImageJob job, IDiskLayout layout)
    {
        if (InProcessImager.IsDevicePath(job.OutputPath))
        {
            throw new OutputIsSourceException($"{job.OutputPath} is a device. Cinder writes images to files only. Nothing was written.");
        }
        return InProcessImager.IsDevicePath(job.SourceDevice) ? CheckDevice(job, layout) : CheckFiles(job);
    }

    private static string? CheckFiles(ImageJob job)
    {
        if (!File.Exists(job.SourceDevice))
        {
            return null;   // a stream with a descriptive name; the caller opened it
        }
        var source = EvidenceOpener.FilesOf(job.SourceDevice)
            .Select(f => (Path: f, Id: Identity(f))).ToList();
        foreach (var target in TargetsOf(job))
        {
            var id = Identity(target);
            var hit = source.FirstOrDefault(s => s.Id == id);
            if (hit.Path is not null)
            {
                throw new OutputIsSourceException(
                    $"The image would be written over its own source: {target} is {(hit.Path == target ? "part of the evidence" : "the same file as " + hit.Path)}. " +
                    "Nothing was written. Choose another place for the image.");
            }
        }
        return null;
    }

    private static string? CheckDevice(ImageJob job, IDiskLayout layout)
    {
        IReadOnlyList<DiskExtent>? source, output;
        try
        {
            source = layout.OfDevice(job.SourceDevice);
            output = layout.OfFile(job.OutputPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "It could not be checked that the image is not on the disk being imaged: " + ex.Message;
        }
        if (source is null || output is null)
        {
            return $"It could not be checked that the image is not on the disk being imaged: the disk behind {(source is null ? "the source" : "the output folder")} is not known.";
        }
        if (source.Any(s => output.Any(o => s.Overlaps(o))))
        {
            throw new OutputIsSourceException(
                $"The image would be written onto the disk being imaged: {Path.GetDirectoryName(Path.GetFullPath(job.OutputPath))} is on {job.SourceDevice}. " +
                "That overwrites free space of the evidence. Nothing was written. Save the image to another disk.");
        }
        return null;
    }

    /// <summary>Every existing file the job could replace or delete.</summary>
    private static IEnumerable<string> TargetsOf(ImageJob job)
    {
        var output = Path.GetFullPath(job.OutputPath);
        var named = new[] { output, output + InProcessImager.PartialSuffix }.Concat(InProcessImager.CompanionsOf(output));
        if (job.Format == ImageFormat.Ewf)
        {
            named = named.Concat(Ewf.EwfWriter.ExistingChain(output, InProcessImager.PartialSuffix));
        }
        return named.Distinct().Where(File.Exists);
    }

    private static string Identity(string path)
    {
        if (OperatingSystem.IsWindows() && WindowsDisks.FileIdentity(path) is { } id)
        {
            return id;
        }
        if (OperatingSystem.IsLinux() && LinuxDisks.FileIdentity(path) is { } inode)
        {
            return inode;
        }
        var full = Canonical(path);
        return OperatingSystem.IsLinux() ? full : full.ToUpperInvariant();
    }

    /// <summary>The path with every symbolic link in it resolved. Parts that do not exist are kept as written.</summary>
    internal static string Canonical(string path)
    {
        var full = Path.GetFullPath(path);
        var current = Path.GetPathRoot(full) ?? "/";
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            try
            {
                FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
                current = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? current;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return current;
    }
}
