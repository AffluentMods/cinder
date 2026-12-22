using System.Globalization;

namespace Cinder.App.ViewModels.Tools;

// ===================== Network history (SOFTWARE hive) =====================

public sealed partial class WifiHistoryTool
{
    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    private static ParseResult Parse(string path, CancellationToken ct)
    {
        var opened = HiveReader.Load(path);
        return opened.Finish(Parse(opened.Hive, path, ct));
    }

    private static ParseResult Parse(global::Registry.RegistryHive hive, string path, CancellationToken ct)
    {
        if (hive.GetKey(@"Microsoft\Windows NT\CurrentVersion") is null)
        {
            throw new InvalidOperationException(
                $"{Path.GetFileName(path)} has no Microsoft\\Windows NT\\CurrentVersion key, so it is not a SOFTWARE hive. " +
                "Wi-Fi history reads Windows\\System32\\config\\SOFTWARE.");
        }

        var rows = new List<object>();
        var root = hive.GetKey(@"Microsoft\Windows NT\CurrentVersion\NetworkList\Profiles");
        if (root is null)
        {
            return new ParseResult(rows, false, null,
                "This SOFTWARE hive has no NetworkList\\Profiles key: no network profile is recorded in it.");
        }
        foreach (var profile in root.SubKeys)
        {
            ct.ThrowIfCancellationRequested();
            rows.Add(new
            {
                ProfileId = profile.KeyName,
                Name = HiveReader.Value(profile, "ProfileName"),
                Description = HiveReader.Value(profile, "Description"),
                Medium = DescribeNameType(HiveReader.Value(profile, "NameType")),
                Category = DescribeCategory(HiveReader.Value(profile, "Category")),
                // Windows stores these two as SYSTEMTIME in the computer's local time zone.
                FirstConnectedLocal = DecodeSystemTime(HiveReader.RawValue(profile, "DateCreated")),
                LastConnectedLocal = DecodeSystemTime(HiveReader.RawValue(profile, "DateLastConnected")),
                KeyLastWrite = HiveReader.LastWrite(profile),
            });
        }
        return new ParseResult(rows, false, null, rows.Count == 0 ? "The NetworkList\\Profiles key is present but empty." : null);
    }

    /// <summary>
    /// Decodes a 16-byte SYSTEMTIME (year, month, day-of-week, day, hour, minute, second, ms).
    /// It carries no time zone: the value is the wall-clock time on the computer, so the text
    /// has no "Z". Returns an empty string for anything that is not a plausible date.
    /// </summary>
    internal static string DecodeSystemTime(byte[]? raw)
    {
        if (raw is not { Length: >= 16 })
        {
            return "";
        }
        int year = BitConverter.ToUInt16(raw, 0), month = BitConverter.ToUInt16(raw, 2), day = BitConverter.ToUInt16(raw, 6);
        int hour = BitConverter.ToUInt16(raw, 8), minute = BitConverter.ToUInt16(raw, 10), second = BitConverter.ToUInt16(raw, 12);
        if (year is < 1980 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour > 23 || minute > 59 || second > 59)
        {
            return "";
        }
        return new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
    }

    internal static string DescribeCategory(string value) => value.Trim() switch
    {
        "0" => "Public",
        "1" => "Private",
        "2" => "Domain",
        "" => "",
        var other => other,
    };

    internal static string DescribeNameType(string value) => value.Trim() switch
    {
        "71" => "Wireless",
        "6" => "Wired",
        "23" => "Mobile broadband",
        "" => "",
        var other => $"Type {other}",
    };
}
