namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// The shape shared by the tools that read either one file or every matching file in a folder
/// (Prefetch, LNK, Jump lists). A single file that cannot be parsed is an error. In a folder,
/// one bad file must not hide the good ones, so it becomes a row with a note and is counted.
/// </summary>
internal static class FolderScan
{
    /// <summary>
    /// One folder, no subfolders, nothing left out. The framework default skips hidden and
    /// system entries, and evidence is full of those: everything in $Recycle.Bin is both.
    /// </summary>
    public static readonly EnumerationOptions TopLevel = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        MatchCasing = MatchCasing.CaseInsensitive,
        AttributesToSkip = default,
    };

    /// <summary>The status note for a folder scan: null when every file parsed and every subfolder opened.</summary>
    public static string? Note(int files, int failed, int skippedFolders = 0)
    {
        var parts = new List<string>(2);
        if (failed > 0)
        {
            parts.Add($"Read {files - failed:N0} of {files:N0} files; {failed:N0} could not be parsed and each has a row with the reason in its Note column.");
        }
        if (SkippedNote(skippedFolders) is { } skipped)
        {
            parts.Add(skipped);
        }
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    /// <summary>The sentence for subfolders that could not be opened, or null when there were none.</summary>
    public static string? SkippedNote(int skippedFolders) => skippedFolders switch
    {
        <= 0 => null,
        1 => "1 subfolder could not be opened and was skipped, so anything in it is not shown.",
        _ => $"{skippedFolders:N0} subfolders could not be opened and were skipped, so anything in them is not shown.",
    };

    /// <summary>A path as shown in the grid: relative to the folder the examiner picked.</summary>
    public static string Display(string root, string file) => Path.GetRelativePath(root, file);
}
