using System.Globalization;
using Cinder.App.Services;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

/// <summary>Helpers shared by the registry-backed tools.</summary>
internal static class HiveReader
{
    /// <summary>Opens and parses a hive, turning "this is not a hive" into a sentence an examiner can act on.</summary>
    public static global::Registry.RegistryHive Open(string path, bool recoverDeleted = false) => Load(path, recoverDeleted).Hive;

    /// <summary>
    /// Opens a hive, brings it up to date from the transaction logs beside it when its header
    /// says it needs that, and says what could not be. The files themselves are only read.
    /// </summary>
    public static OpenedHive Load(string path, bool recoverDeleted = false)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            string? gap = null, note = null;
            var replayed = 0;
            if (HiveLogs.IsDirty(bytes))
            {
                var logs = HiveLogs.Beside(path);
                var applied = 0;
                if (logs.Count > 0)
                {
                    (bytes, applied) = HiveLogs.Apply(bytes, logs.Select(File.ReadAllBytes));
                }
                replayed = applied;
                if (applied > 0)
                {
                    note = $"This hive was copied before Windows had finished writing to it. {applied:N0} pending " +
                           $"update{(applied == 1 ? " was" : "s were")} read from the transaction logs beside it, so the newest changes are included.";
                }
                else
                {
                    gap = "This hive was copied before Windows had finished writing to it, so its newest changes are missing. " +
                          (logs.Count == 0
                              ? $"They are in {Path.GetFileName(path)}.LOG1 and .LOG2, which are not beside the hive. Collect them into the same folder and open the hive again."
                              : "The transaction logs beside it do not hold usable updates for it.");
                }
            }
            var hive = new global::Registry.RegistryHive(bytes, path) { RecoverDeleted = recoverDeleted };
            hive.ParseHive();
            return new OpenedHive(hive, replayed, note, gap, hive.HardParsingErrors);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The library repeats the full path in its message; the file is already named.
            var reason = ex.Message.Replace(path, "the file", StringComparison.OrdinalIgnoreCase);
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} could not be read as a Windows registry hive: {reason}", ex);
        }
    }

    public static string Value(global::Registry.Abstractions.RegistryKey key, string name) =>
        key.Values.FirstOrDefault(v => string.Equals(v.ValueName, name, StringComparison.OrdinalIgnoreCase))?.ValueData ?? "";

    public static byte[]? RawValue(global::Registry.Abstractions.RegistryKey key, string name) =>
        key.Values.FirstOrDefault(v => string.Equals(v.ValueName, name, StringComparison.OrdinalIgnoreCase))?.ValueDataRaw;

    public static string LastWrite(global::Registry.Abstractions.RegistryKey key) =>
        key.LastWriteTime?.ToString("u", CultureInfo.InvariantCulture) ?? "";

    /// <summary>The ControlSet00N keys of a SYSTEM hive, in name order. Empty for any other hive.</summary>
    public static List<global::Registry.Abstractions.RegistryKey> ControlSets(global::Registry.RegistryHive hive)
    {
        var sets = new List<global::Registry.Abstractions.RegistryKey>();
        foreach (var name in hive.Root.SubKeys
                     .Select(k => k.KeyName)
                     .Where(n => n.StartsWith("ControlSet", StringComparison.OrdinalIgnoreCase))
                     .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
        {
            if (hive.GetKey(name) is { } key)
            {
                sets.Add(key);
            }
        }
        return sets;
    }
}

/// <summary>A parsed hive and what the examiner has to know about it.</summary>
/// <param name="Hive">The hive, with its transaction logs applied when that was needed and possible.</param>
/// <param name="LogUpdates">How many updates were read from the transaction logs.</param>
/// <param name="Note">Says the logs were applied, or null.</param>
/// <param name="Gap">Says the newest changes are missing, or null when the hive is up to date.</param>
/// <param name="DamagedRecords">Records inside the hive that could not be parsed.</param>
internal sealed record OpenedHive(global::Registry.RegistryHive Hive, int LogUpdates, string? Note, string? Gap, int DamagedRecords)
{
    /// <summary>Records what the hive could not give in <paramref name="coverage"/>.</summary>
    public void AddGapsTo(ScanCompleteness coverage, string path)
    {
        if (Gap is not null)
        {
            coverage.Add(ScanGapKind.Damaged, path, Gap);
        }
        if (DamagedRecords > 0)
        {
            coverage.Add(ScanGapKind.Damaged, path, "registry records that could not be parsed", DamagedRecords);
        }
    }

    /// <summary>Adds what the hive could not give to a tool's result, so the banner, the export and the log all carry it.</summary>
    public ParseResult Finish(ParseResult result)
    {
        var coverage = result.Completeness;
        if (DamagedRecords > 0)
        {
            coverage ??= new ScanCompleteness();
            coverage.Add(ScanGapKind.Damaged, Path.GetFileName(Hive.HivePath ?? "") is { Length: > 0 } name ? name : "hive",
                "registry records that could not be parsed", DamagedRecords);
        }
        var note = string.Join(" ", new[] { result.Note, Note }.Where(s => s is not null));
        var cut = result.Truncated ? result.TruncationReason ?? SidecarToolViewModel.DescribeTruncation(result.Rows.Count, result.AvailableRows) : null;
        var reason = string.Join(" ", new[] { Gap, cut }.Where(s => s is not null));
        return result with
        {
            Completeness = coverage,
            Note = note.Length == 0 ? null : note,
            Truncated = result.Truncated || Gap is not null,
            TruncationReason = reason.Length == 0 ? null : reason,
            CustodyDetail = Note is null && Gap is null
                ? result.CustodyDetail
                : new { TransactionLogUpdatesApplied = LogUpdates, NewestChangesMissing = Gap is not null, Run = result.CustodyDetail },
        };
    }
}
