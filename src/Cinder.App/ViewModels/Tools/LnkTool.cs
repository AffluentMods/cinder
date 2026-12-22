using System.Globalization;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

// ===================== LNK shortcuts (.lnk) =====================

public sealed partial class LnkTool
{
    private const int RowBudget = 10_000;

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

        int files = 0, failed = 0;
        var truncated = false;
        var skips = new ScanCompleteness();
        foreach (var lnk in EvidenceFolder.Files(path, skips, ct)
                     .Where(f => Path.GetExtension(f).Equals(".lnk", StringComparison.OrdinalIgnoreCase)))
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
                rows.Add(ParseOne(lnk, FolderScan.Display(path, lnk)));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                skips.Add(ScanGapKind.UnreadFile, lnk, ex.Message);
                rows.Add(Row(FolderScan.Display(path, lnk), "", "", "", "", "", "", "", "", "", $"Could not parse: {ex.Message}"));
            }
        }
        if (files == 0)
        {
            throw new InvalidOperationException(
                "This folder has no .lnk files in it or in its subfolders." +
                (FolderScan.SkippedNote((int)skips.Count(ScanGapKind.UnreadFolder)) is { } skipped ? " " + skipped : ""));
        }
        return new ParseResult(rows, truncated, Note: FolderScan.Note(files, failed), Completeness: skips);
    }

    private static object ParseOne(string path, string display)
    {
        var bytes = File.ReadAllBytes(path);
        var lnk = new Lnk.LnkFile(bytes, path, codepage: 1252);
        // The tracker block is where the machine name and MAC address live. Not every shortcut has one.
        var tracker = lnk.ExtraBlocks?.OfType<Lnk.ExtraData.TrackerDataBaseBlock>().FirstOrDefault();
        return Row(
            display,
            lnk.LocalPath ?? lnk.NetworkShareInfo?.NetworkShareName ?? "",
            lnk.Arguments ?? "",
            lnk.WorkingDirectory ?? "",
            // The target's own timestamps as recorded in the shortcut header, not the .lnk file's.
            HeaderTime(lnk.Header?.TargetCreationDate),
            HeaderTime(lnk.Header?.TargetModificationDate),
            HeaderTime(lnk.Header?.TargetLastAccessedDate),
            lnk.VolumeInfo?.VolumeSerialNumber ?? "",
            tracker?.MachineId ?? "",
            tracker?.MacAddress ?? "",
            "");
    }

    /// <summary>A shortcut header time, or null when it was never set (a FILETIME of zero reads as 1601).</summary>
    internal static DateTimeOffset? Time(DateTimeOffset? t) => t is { Year: > 1601 } v ? v.ToUniversalTime() : null;

    /// <summary>A shortcut header time as UTC text. An unset time is blank, not a date.</summary>
    internal static string HeaderTime(DateTimeOffset? t) => Time(t)?.ToString("u", CultureInfo.InvariantCulture) ?? "";

    private static object Row(string source, string target, string args, string workingDir,
                              string created, string modified, string accessed,
                              string volumeSerial, string machineId, string mac, string note) => new
                              {
                                  Source = source,
                                  Target = target,
                                  Args = args,
                                  WorkingDir = workingDir,
                                  TargetCreated = created,
                                  TargetModified = modified,
                                  TargetAccessed = accessed,
                                  VolumeSerial = volumeSerial,
                                  MachineId = machineId,
                                  MacAddress = mac,
                                  Note = note,
                              };
}
