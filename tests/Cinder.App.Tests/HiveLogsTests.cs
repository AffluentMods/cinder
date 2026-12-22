using System.IO.Compression;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Evidence;
using Cinder.Core.Export;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// A hive copied from a running computer lags behind its transaction logs. The fixture is a tiny
/// hive written by Windows: the hive holds the value "first", and its .LOG1 holds the change that
/// added "second" and had not reached the hive yet.
/// </summary>
public sealed class HiveLogsTests : IDisposable
{
    private const string DirtyHive = "H4sIAAAAAAACCu2Yv0vDQBTHv7laB6uoWKFjXZyMaKo1HaQ66CCC2BZ06GK00Vorpa0/ahEEFwcnJ0cHB/8LV/8DF4UugoKIkzgZ3+USrCAO4iK+D7y8H/fy7nJ5GXLl3KrdAiBAUrucGe87udU0z5dIOyqNLmVnkUEORZTIWkMe2+RVUMMORrBMVgmjGMQ6eQZlpDGHabpjAZNIYQo/o1ysFve8tYH5NZKRRIh3gWEYhmEYhmEY5n+wZuU34f3f+9Sa/rWPHMfZLAwgnZ11Y4Jiu+3qLEBySgFKcaQt9amnW7+Yq5+kblpGIp4YXtHjQ4al52LWiL5kji3rS/F4jCK2GTOH9oHFN8epFKg+lMh5jzU5b/ggQ7pEEpbrd8cy7nq6KSK1pnlP1PXzfRF4VGcgIowkOv2a6ioiKiZcr1P4A59zg+1/pAe0oFpvL12ezudDd2fGS8/1zdtD4PsxyYXbH1HUDz/6I9pU2/GQW9IQ6l36/SJpa2o9WTK1pdrxmXI2bA0TQsUa5G8Xgm7ulVD7LcXOlytV0vdyHDpsOpMq0zlU1av5SvELyo908LfOMAzDMAzDMMz/5h3odFL4ACAAAA==";
    private const string Log1 = "H4sIAAAAAAACCu2Uv0tbURTHv+89EkQD2jZCoFLi0qW+1iaaJoM/OkSkaIsasEMW8+OZGBNDXpoaRXDo0MFJl4wODm7+A4WuHbu5tNBFSKAUh6Kbr+e++55JQRxEBOF84Lzz495z73n3Hm4lu2xoAITUv74ZG9z9qSiO7yURdpAEfdJOIoEsiiiTlUMeNfJM1PERI0iTVcYonmOFvBDNWMA7TFHGIl5jHnHcjEqxWtxwagNza4wHYj3TtZk4nkhf67jnvU+LR93Pym9ftB7PnQ8EvsAZy6XyJdd2qXfczWfLskqFISwkZ+yYSrF1n1xT0KAATbGELXTD0d4r6ntKshlNhWKR2MuMHhkOpfRsODWiL0VfpfWlSCRMESMajg5vAe8vLMss0PqQIvbdUcS+/u0E6TKJn2I5eyxh1/OAIkIrivNHfTc/SxW/5fmpfkyg111TftWAjKm216u6A//P9fjuSd8oHllvP33+HMz1nOyHzh4d/7hoadePCQ7t/ggi+Xf2sj+CHWtbDnZck3fp9otAnNFDtPt1/oNsx1Oas2oomFRl7Bf5tYLHvtJvqjxvIUa+YlZJN8U4dBj0hlXo3ao6a3aJGmm+zPfae3Vp7Xwzm14rZdr5Jr1/aayhhMxlHSK/Ke8a3338zjAMwzAMwzAMwzAMwzAMwzAMwzB3xz9/rw9AACAAAA==";

    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-hive-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private static byte[] Unpack(string packed)
    {
        using var gz = new GZipStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    private string Hive(string name = "NTUSER.DAT")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, Unpack(DirtyHive));
        return path;
    }

    private static List<string?> Names(ParseResult result) => [.. result.Rows.Select(r => TabularExporter.ToDictionary(r)["Name"])];

    [Fact]
    public void Changes_still_in_the_transaction_log_are_read_and_the_evidence_is_not_touched()
    {
        var path = Hive();
        File.WriteAllBytes(path + ".log1", Unpack(Log1));   // triage tools do not agree on the case
        var before = File.ReadAllBytes(path);

        var result = RegistryTool.Parse(path, CancellationToken.None);

        Names(result).Should().BeEquivalentTo("first", "second");
        result.Truncated.Should().BeFalse();
        result.Note.Should().Contain("transaction logs");
        File.ReadAllBytes(path).Should().Equal(before);
        Directory.GetFiles(_dir).Should().HaveCount(2, "nothing is written beside the evidence");
    }

    [Fact]
    public void A_hive_without_its_logs_says_the_newest_changes_are_missing()
    {
        var result = RegistryTool.Parse(Hive(), CancellationToken.None);

        Names(result).Should().Equal("first");
        result.Truncated.Should().BeTrue();
        result.TruncationReason.Should().Contain("newest changes are missing").And.Contain(".LOG1");
    }

    [Fact]
    public void A_damaged_log_entry_is_not_applied()
    {
        var path = Hive();
        var log = Unpack(Log1);
        log[^1] ^= 0xFF;
        log[1024] ^= 0xFF;
        File.WriteAllBytes(path + ".LOG1", log);

        var result = RegistryTool.Parse(path, CancellationToken.None);

        Names(result).Should().Equal("first");
        result.TruncationReason.Should().Contain("do not hold usable updates");
    }

    [Fact]
    public void Log_entries_that_do_not_follow_on_from_the_hive_are_not_applied()
    {
        var hive = Unpack(DirtyHive);
        BitConverter.TryWriteBytes(hive.AsSpan(8), 1u);   // two changes behind the oldest entry in the log

        HiveLogs.Apply(hive, [Unpack(Log1)]).Applied.Should().Be(0);
    }

    [Fact]
    public void A_clean_hive_is_left_alone()
    {
        var hive = Unpack(DirtyHive);
        BitConverter.TryWriteBytes(hive.AsSpan(4), BitConverter.ToUInt32(hive, 8));
        HiveLogs.IsDirty(hive).Should().BeFalse();
    }

    [Fact]
    public async Task The_timeline_reports_a_hive_that_is_behind_Async()
    {
        Hive();
        var stats = await TimelineIngester.IngestAsync(new Cinder.Search.SuperTimeline(), _dir);
        stats.Completeness.Count(ScanGapKind.Damaged).Should().Be(1);
        stats.Completeness.Examples.Should().ContainSingle().Which.Reason.Should().Contain("newest changes are missing");
    }
}
