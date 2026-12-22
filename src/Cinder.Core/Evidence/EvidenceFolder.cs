using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security;

namespace Cinder.Core.Evidence;

/// <summary>
/// The one way Cinder walks a folder of evidence. Hidden and system entries are included (the
/// framework default leaves them out, and evidence is full of them), links and junctions are
/// not followed (they can loop, or lead out of the evidence and onto the examiner's own disk),
/// and anything that could not be opened is recorded instead of passed over in silence.
/// </summary>
public static class EvidenceFolder
{
    private static readonly EnumerationOptions Everything = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = false,
        AttributesToSkip = default,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// Every file under <paramref name="root"/>, in a stable order. Folders that cannot be
    /// opened and links that were not followed are added to <paramref name="completeness"/>. If
    /// the root itself cannot be opened, that is thrown. A root that is itself a link is
    /// followed, because it is what the examiner picked.
    /// </summary>
    public static IEnumerable<string> Files(string root, ScanCompleteness completeness, CancellationToken ct = default) =>
        Files(root, completeness, ct, List);

    /// <summary>The walk itself. <paramref name="list"/> lets tests stand in for the file system.</summary>
    internal static IEnumerable<string> Files(
        string root, ScanCompleteness completeness, CancellationToken ct, Func<string, IEnumerable<Entry>> list)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        ArgumentNullException.ThrowIfNull(completeness);
        return Walk(root, completeness, ct, list);
    }

    private static IEnumerable<string> Walk(
        string root, ScanCompleteness completeness, CancellationToken ct, Func<string, IEnumerable<Entry>> list)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = pending.Pop();
            List<Entry> entries;
            try
            {
                entries = [.. list(dir)];
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
            {
                if (ReferenceEquals(dir, root))
                {
                    throw;
                }
                completeness.Add(ScanGapKind.UnreadFolder, dir, ex.Message);
                continue;
            }
            entries.Sort(static (a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));

            foreach (var e in entries)
            {
                if (e.IsLink)
                {
                    completeness.Add(ScanGapKind.LinkNotFollowed, e.Path, "symbolic link or junction");
                }
                else if (!e.IsFolder)
                {
                    yield return e.Path;
                }
            }
            for (var i = entries.Count - 1; i >= 0; i--)
            {
                if (entries[i] is { IsFolder: true, IsLink: false })
                {
                    pending.Push(entries[i].Path);
                }
            }
        }
    }

    private static IEnumerable<Entry> List(string dir)
    {
        foreach (var info in new DirectoryInfo(dir).EnumerateFileSystemInfos("*", Everything))
        {
            // LinkTarget is set only for symbolic links and junctions. A OneDrive placeholder or
            // a deduplicated file is also a reparse point, but it is a real file and is read.
            var isLink = info.Attributes.HasFlag(FileAttributes.ReparsePoint) && IsLink(info);
            yield return new Entry(info.FullName, info is DirectoryInfo, isLink);
        }
    }

    private static bool IsLink(FileSystemInfo info)
    {
        try
        {
            return info.LinkTarget is not null || (OperatingSystem.IsWindows() && IsMountPoint(info));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;   // cannot tell where it leads, so do not go there
        }
    }

    /// <summary>
    /// True for a folder another volume is mounted on. LinkTarget is null for those, and
    /// following one leaves the evidence for whatever disk happens to be mounted there.
    /// </summary>
    [SupportedOSPlatform("windows")]
    private static bool IsMountPoint(FileSystemInfo info)
    {
        const uint MountPointTag = 0xA0000003;
        if (info is not DirectoryInfo)
        {
            return false;
        }
        var handle = FindFirstFileW(info.FullName, out var data);
        if (handle == -1)
        {
            return false;
        }
        FindClose(handle);
        return data.Reserved0 == MountPointTag;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct FindData
    {
        public uint Attributes;
        public long Created;
        public long Accessed;
        public long Written;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Reserved0;   // the reparse tag, when the entry is a reparse point
        public uint Reserved1;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string FileName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 14)] public string ShortName;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern nint FindFirstFileW(string path, out FindData data);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FindClose(nint handle);

    internal readonly record struct Entry(string Path, bool IsFolder, bool IsLink);
}
