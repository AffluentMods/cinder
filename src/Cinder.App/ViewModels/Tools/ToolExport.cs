using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.Core.Custody;
using Cinder.Core.Export;

namespace Cinder.App.ViewModels.Tools;

/// <summary>
/// One export path for every tool that shows a table: ask where to save, write CSV or JSON
/// through <see cref="TabularExporter"/> (which carries the spreadsheet formula guard), and
/// record the export in the custody log when a case is open. Returns the line to show in the
/// tool's status, or null when the examiner cancelled the save dialog.
/// </summary>
internal static class ToolExport
{
    /// <summary>
    /// Writes what the exported rows do not cover to <c>&lt;export&gt;.coverage.txt</c>, so the
    /// warning travels with the file instead of staying on the screen it was exported from. The
    /// rows themselves stay plain CSV or JSON for other programs to read. Returns the path, or
    /// null when the result was complete; a notes file left by an earlier export to the same
    /// name is then removed, because it would describe rows that are no longer there.
    /// </summary>
    public static async Task<string?> WriteCoverageNotesAsync(
        string exportPath, string title, string? evidence, string? notice,
        Cinder.Core.Evidence.ScanCompleteness? completeness, CancellationToken ct)
    {
        var notesPath = exportPath + ".coverage.txt";
        if (notice is null && completeness is not { IsComplete: false })
        {
            File.Delete(notesPath);
            return null;
        }
        var text = new System.Text.StringBuilder()
            .AppendLine($"{title}: this export does not cover all of the evidence.")
            .AppendLine($"Export: {Path.GetFileName(exportPath)}")
            .AppendLine($"Evidence: {evidence}")
            .AppendLine()
            .AppendLine(notice ?? completeness!.Describe());
        if (completeness?.Examples is { Count: > 0 } examples)
        {
            text.AppendLine().AppendLine("Named examples (the counts above are exact, this list is capped):");
            foreach (var gap in examples)
            {
                text.AppendLine($"  {gap.Kind}: {gap.What} ({gap.Reason})");
            }
        }
        await File.WriteAllTextAsync(notesPath, text.ToString(), ct).ConfigureAwait(false);
        return notesPath;
    }

    /// <summary>
    /// What an export has to say about the rows besides the rows themselves: the evidence they
    /// came from, what they do not cover, and the case they were produced under.
    /// </summary>
    internal sealed record Source(
        string Title, string? Evidence = null, string? Notice = null,
        Cinder.Core.Evidence.ScanCompleteness? Completeness = null, object? Detail = null);

    /// <summary>
    /// Asks where to save and writes the rows. <paramref name="custodyCase"/> is the case the
    /// rows were produced under; when it is left out, the case that is open now is used.
    /// </summary>
    public static async Task<string?> SaveRowsAsync(
        string toolId, string baseName, string format, IReadOnlyList<object> rows, CancellationToken ct,
        Source? source = null, CaseSession? custodyCase = null)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        custodyCase ??= ActiveCaseContext.Current;
        if (rows.Count == 0)
        {
            return "Nothing to export yet.";
        }
        var ext = string.Equals(format, "json", StringComparison.OrdinalIgnoreCase) ? "json" : "csv";
        var path = await ToolDialog.SaveFileAsync($"Export as {ext.ToUpperInvariant()}", $"{baseName}.{ext}", ext);
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }
        return ct.IsCancellationRequested
            ? "Export cancelled."
            : await WriteRowsAsync(toolId, path, ext, rows, source, custodyCase);
    }

    /// <summary>
    /// Writes the rows, the coverage notes beside them, and the custody entry. Once the file has
    /// been started nothing here can be cancelled, because a file with no record of it is worse
    /// than a finished one nobody wanted.
    /// </summary>
    internal static async Task<string> WriteRowsAsync(
        string toolId, string path, string ext, IReadOnlyList<object> rows, Source? source, CaseSession? custodyCase)
    {
        try
        {
            var n = await Task.Run(() =>
            {
                if (ext == "json")
                {
                    using var fs = File.Create(path);
                    return TabularExporter.WriteJson(rows, fs);
                }
                using var w = new StreamWriter(path, false, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                return TabularExporter.WriteCsv(rows, w);
            });
            var notes = await WriteCoverageNotesAsync(
                path, source?.Title ?? toolId, source?.Evidence, source?.Notice, source?.Completeness, CancellationToken.None);
            await LogExportAsync(custodyCase, toolId, ext, path, n, source, notes);
            return $"Exported {n:N0} row{(n == 1 ? "" : "s")} to {path}" + Aftermath(notes, custodyCase);
        }
        catch (Exception ex)
        {
            return $"Export failed: {ex.Message}";
        }
    }

    /// <summary>The custody entry for one export, in one shape whichever tool wrote it.</summary>
    internal static Task<bool> LogExportAsync(
        CaseSession? custodyCase, string toolId, string format, string path, long rows, Source? source, string? coverageNotes) =>
        ActiveCaseContext.LogAsync(custodyCase, CustodyAction.DataExported, new
        {
            Tool = toolId,
            Format = format,
            Path = path,
            Rows = rows,
            source?.Evidence,
            Truncated = coverageNotes is not null,
            CoverageNotes = coverageNotes,
            source?.Detail,
        }, CancellationToken.None);

    /// <summary>What the status line adds after an export: where the gaps are written, and which case it was logged to.</summary>
    internal static string Aftermath(string? coverageNotes, CaseSession? custodyCase) =>
        (coverageNotes is null ? "" : $". It does not cover everything; what is missing is written in {Path.GetFileName(coverageNotes)} beside it.") +
        (custodyCase is not null && ActiveCaseContext.Current is { } open && !custodyCase.IsSameCase(open)
            ? $" Recorded in the custody log of \"{custodyCase.Name}\", the case these results came from."
            : "");
}
