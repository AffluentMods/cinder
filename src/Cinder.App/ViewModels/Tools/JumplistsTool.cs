using System.Globalization;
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
            ParseOne(path, Path.GetFileName(path), rows);
            return ParseResult.WithBudget(rows, RowBudget);
        }

        int files = 0, failed = 0;
        var skips = new ScanCompleteness();
        foreach (var f in EvidenceFolder.Files(path, skips, ct).Where(IsJumpList))
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= RowBudget) break;
            files++;
            try
            {
                ParseOne(f, FolderScan.Display(path, f), rows);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                rows.Add(Row(Path.GetExtension(f).TrimStart('.'), FolderScan.Display(path, f), "", "", "", "", "", "", false, "", $"Could not parse: {ex.Message}"));
            }
        }
        if (files == 0)
        {
            throw new InvalidOperationException(
                "This folder has no jump list files. Pick a Recent\\AutomaticDestinations or Recent\\CustomDestinations folder." +
                (FolderScan.SkippedNote((int)skips.Count(ScanGapKind.UnreadFolder)) is { } skipped ? " " + skipped : ""));
        }
        return ParseResult.WithBudget(rows, RowBudget, FolderScan.Note(files, failed, (int)skips.Count(ScanGapKind.UnreadFolder)));
    }

    private static void ParseOne(string path, string display, List<object> rows)
    {
        var bytes = File.ReadAllBytes(path);
        if (Path.GetExtension(path).Equals(".automaticDestinations-ms", StringComparison.OrdinalIgnoreCase))
        {
            var jl = new JumpList.Automatic.AutomaticDestination(bytes, path, codepage: 1252);
            foreach (var e in jl.DestListEntries)
            {
                rows.Add(Row("automatic", display, jl.AppId?.AppId ?? "", jl.AppId?.Description ?? "",
                    e.Path ?? "", e.Hostname ?? "",
                    e.LastModified.ToString("u", CultureInfo.InvariantCulture),
                    e.CreatedOn.ToString("u", CultureInfo.InvariantCulture),
                    e.Pinned, e.MacAddress ?? "", ""));
            }
        }
        else
        {
            var jl = new JumpList.Custom.CustomDestination(bytes, path, codepage: 1252);
            foreach (var e in jl.Entries)
            {
                foreach (var lnk in e.LnkFiles ?? [])
                {
                    rows.Add(Row("custom", display, jl.AppId?.AppId ?? "", jl.AppId?.Description ?? "",
                        lnk.LocalPath ?? "", "",
                        LnkTool.HeaderTime(lnk.Header?.TargetModificationDate),
                        LnkTool.HeaderTime(lnk.Header?.TargetCreationDate),
                        false, "", ""));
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
