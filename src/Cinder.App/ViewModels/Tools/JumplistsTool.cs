using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

// ===================== Jump lists =====================

public sealed partial class JumplistsTool
{
    private const int RowBudget = 20_000;

    public override bool AcceptsFolder => true;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static bool IsJumpList(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".automaticDestinations-ms", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".customDestinations-ms", StringComparison.OrdinalIgnoreCase);
    }

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var rows = new List<object>();
        if (!Directory.Exists(path))
        {
            if (!IsJumpList(path))
            {
                throw new InvalidOperationException(
                    "Jump lists reads .automaticDestinations-ms and .customDestinations-ms files. This file is neither.");
            }
            return new ParseResult(rows, Truncated: RowBudgets.Take(Entries(path, Path.GetFileName(path)), RowBudget, rows, static r => r));
        }

        int files = 0, failed = 0;
        var truncated = false;
        var skips = new ScanCompleteness();
        foreach (var f in EvidenceFolder.Files(path, skips, ct).Where(IsJumpList))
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
                truncated |= RowBudgets.Take(Entries(f, FolderScan.Display(path, f)), RowBudget - rows.Count, rows, static r => r);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                skips.Add(ScanGapKind.UnreadFile, f, ex.Message);
                rows.Add(Row(Path.GetExtension(f).TrimStart('.'), FolderScan.Display(path, f), "", "", "", "", "", "", false, "", $"Could not parse: {ex.Message}"));
            }
        }
        if (files == 0)
        {
            throw new InvalidOperationException(
                "This folder has no jump list files. Pick a Recent\\AutomaticDestinations or Recent\\CustomDestinations folder." +
                (FolderScan.SkippedNote((int)skips.Count(ScanGapKind.UnreadFolder)) is { } skipped ? " " + skipped : ""));
        }
        return new ParseResult(rows, truncated, Note: FolderScan.Note(files, failed), Completeness: skips);
    }

    private static IEnumerable<object> Entries(string path, string display)
    {
        var bytes = File.ReadAllBytes(path);
        if (Path.GetExtension(path).Equals(".automaticDestinations-ms", StringComparison.OrdinalIgnoreCase))
        {
            var jl = new JumpList.Automatic.AutomaticDestination(bytes, path, codepage: 1252);
            foreach (var e in jl.DestListEntries)
            {
                yield return Row("automatic", display, jl.AppId?.AppId ?? "", jl.AppId?.Description ?? "",
                    e.Path ?? "", e.Hostname ?? "",
                    LnkTool.HeaderTime(e.LastModified),
                    LnkTool.HeaderTime(e.CreatedOn),
                    e.Pinned, e.MacAddress ?? "", "");
            }
        }
        else
        {
            var jl = new JumpList.Custom.CustomDestination(bytes, path, codepage: 1252);
            foreach (var e in jl.Entries)
            {
                foreach (var lnk in e.LnkFiles ?? [])
                {
                    yield return Row("custom", display, jl.AppId?.AppId ?? "", jl.AppId?.Description ?? "",
                        lnk.LocalPath ?? "", "",
                        LnkTool.HeaderTime(lnk.Header?.TargetModificationDate),
                        LnkTool.HeaderTime(lnk.Header?.TargetCreationDate),
                        false, "", "");
                }
            }
        }
    }

    private static object Row(string kind, string source, string appId, string appName, string path, string hostname,
                              string lastModified, string createdOn, bool pinned, string mac, string note) => new
                              {
                                  Kind = kind,
                                  Source = source,
                                  AppId = appId,
                                  AppName = appName,
                                  Path = path,
                                  Hostname = hostname,
                                  LastModified = lastModified,
                                  CreatedOn = createdOn,
                                  Pinned = pinned,
                                  MacAddress = mac,
                                  Note = note,
                              };
}
