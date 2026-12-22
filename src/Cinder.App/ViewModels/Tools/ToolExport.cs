using Cinder.App.Services;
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

    public static async Task<string?> SaveRowsAsync(
        string toolId, string baseName, string format, IReadOnlyList<object> rows, CancellationToken ct,
        string? title = null, string? evidence = null, Cinder.Core.Evidence.ScanCompleteness? completeness = null)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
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
            }, ct);
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.DataExported, new { Tool = toolId, Format = ext, Path = path, Rows = n }, ct);
            var notes = completeness is null ? null
                : await WriteCoverageNotesAsync(path, title ?? toolId, evidence, null, completeness, ct);
            return $"Exported {n:N0} row{(n == 1 ? "" : "s")} to {path}"
                + (notes is null ? "" : $". What they do not cover is in {Path.GetFileName(notes)}.");
        }
        catch (OperationCanceledException)
        {
            return "Export cancelled.";
        }
        catch (Exception ex)
        {
            return $"Export failed: {ex.Message}";
        }
    }
}
