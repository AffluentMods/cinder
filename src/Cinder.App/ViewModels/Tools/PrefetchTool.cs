using System.Globalization;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

// ===================== Prefetch (.pf) =====================

public sealed partial class PrefetchTool
{
    private const int RowBudget = 5_000;

    public override bool AcceptsFolder => true;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var rows = new List<object>();
        if (!Directory.Exists(path))
        {
            rows.Add(ParseOne(path, Path.GetFileName(path)));
            return new ParseResult(rows);
        }

        int files = 0, failed = 0, needsWindows = 0;
        var truncated = false;
        var skips = new ScanCompleteness();
        foreach (var pf in EvidenceFolder.Files(path, skips, ct)
                     .Where(f => Path.GetExtension(f).Equals(".pf", StringComparison.OrdinalIgnoreCase)))
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= RowBudget)
            {
                truncated = true;
                break;
            }
            files++;
            try
            {
                rows.Add(ParseOne(pf, FolderScan.Display(path, pf)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                skips.Add(ScanGapKind.UnreadFile, pf, ex.Message);
                if (ex is PlatformNotSupportedException)
                {
                    needsWindows++;
                }
                rows.Add(Row(FolderScan.Display(path, pf), "", 0, "", "", 0, 0, $"Could not parse: {ex.Message}"));
            }
        }
        if (files == 0)
        {
            throw new InvalidOperationException("This folder has no .pf files in it or in its subfolders. Pick the Prefetch folder (Windows\\Prefetch) or a single .pf file.");
        }
        if (needsWindows == files)
        {
            // Every file failed for the same reason: one clear error beats a grid of notes.
            throw new PlatformNotSupportedException(
                "Every Prefetch file in this folder is compressed the way Windows 10 and 11 write them, and unpacking them uses a part of Windows. " +
                "Open the folder with Cinder running on Windows.");
        }
        return new ParseResult(rows, truncated, Note: FolderScan.Note(files, failed), Completeness: skips);
    }

    /// <summary>
    /// Windows 10 and 11 store Prefetch files compressed ("MAM" header), and the only
    /// decompressor is part of Windows. Elsewhere the library fails with a missing-DLL message;
    /// this says what is actually going on.
    /// </summary>
    internal const string NeedsWindows =
        "This Prefetch file is compressed the way Windows 10 and 11 write them, and unpacking it uses a part of Windows. " +
        "Open it with Cinder running on Windows.";

    /// <summary>True when the first bytes are the compressed-Prefetch header.</summary>
    internal static bool IsCompressed(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && head[0] == (byte)'M' && head[1] == (byte)'A' && head[2] == (byte)'M' && (head[3] & 0x7F) == 0x04;

    /// <summary>The message to show instead of parsing, or null when this file can be read here.</summary>
    internal static string? PlatformProblem(ReadOnlySpan<byte> head, bool onWindows) =>
        !onWindows && IsCompressed(head) ? NeedsWindows : null;

    private static object ParseOne(string path, string display)
    {
        Span<byte> head = stackalloc byte[4];
        using (var probe = File.OpenRead(path))
        {
            var read = probe.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (PlatformProblem(head[..read], OperatingSystem.IsWindows()) is { } problem)
            {
                throw new PlatformNotSupportedException(problem);
            }
        }
        var pf = Prefetch.PrefetchFile.Open(path);
        // Run times are most recent first.
        var runTimes = pf.LastRunTimes
            .Select(t => LnkTool.HeaderTime(t))
            .Where(t => t.Length > 0)
            .ToArray();
        return Row(
            display,
            pf.Header?.ExecutableFilename ?? Path.GetFileNameWithoutExtension(path),
            Convert.ToInt32(pf.RunCount, CultureInfo.InvariantCulture),
            runTimes.Length > 0 ? runTimes[0] : "",
            string.Join(", ", runTimes),
            pf.Filenames?.Count ?? 0,
            Convert.ToInt32(pf.TotalDirectoryCount, CultureInfo.InvariantCulture),
            "");
    }

    private static object Row(string file, string executable, int runCount, string lastRun, string allRuns,
                              int filesLoaded, int directories, string note) => new
                              {
                                  File = file,
                                  Executable = executable,
                                  RunCount = runCount,
                                  LastRun = lastRun,
                                  AllRuns = allRuns,
                                  FilesLoaded = filesLoaded,
                                  Directories = directories,
                                  Note = note,
                              };
}
