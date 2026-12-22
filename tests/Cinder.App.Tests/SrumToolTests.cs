using Cinder.App.ViewModels.Tools;
using Cinder.Core.Export;
using FluentAssertions;
using Microsoft.Isam.Esent.Interop;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>SRUM values as the database holds them: UTC times, whatever integer width a column has, and gaps shown as gaps.</summary>
public sealed class SrumToolTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-srum-test-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void A_time_with_no_zone_is_utc_and_is_not_shifted_by_this_workstation()
    {
        var stored = new DateTime(2024, 7, 1, 12, 0, 0, DateTimeKind.Unspecified);
        SrumTool.SrumTime(stored).Should().Be("2024-07-01 12:00:00Z");
        SrumTool.SrumTime(DateTime.SpecifyKind(stored, DateTimeKind.Utc)).Should().Be("2024-07-01 12:00:00Z");
        SrumTool.SrumTime(new DateTime(2024, 7, 1, 12, 0, 0, DateTimeKind.Utc).ToFileTimeUtc()).Should().Be("2024-07-01 12:00:00Z");
        SrumTool.SrumTime(null).Should().BeEmpty();
        SrumTool.SrumTime(long.MaxValue).Should().BeEmpty("a time past the year 9999 is not a time");
    }

    [Fact]
    public void Every_integer_width_reads_as_the_number_it_is()
    {
        object[] sevens = [7L, 7, 7u, 7ul, (short)7, (ushort)7, (byte)7, (sbyte)7];
        sevens.Should().OnlyContain(v => SrumTool.ToNumber(v) == 7m);
        SrumTool.ToNumber(ulong.MaxValue).Should().Be(ulong.MaxValue);
        SrumTool.ToNumber(null).Should().BeNull();
        SrumTool.ToNumber("7").Should().BeNull();
    }

    [Fact]
    public async Task A_database_is_read_end_to_end_with_its_own_times_and_missing_amounts_named_Async()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;   // the database engine is part of Windows
        }
        var path = Path.Combine(_dir, "SRUDB.dat");
        CreateDatabase(path);
        var before = await File.ReadAllBytesAsync(path);

        var tool = new SrumTool();
        await tool.LoadEvidenceCommand.ExecuteAsync(path);

        tool.ErrorMessage.Should().BeNull();
        var rows = tool.Rows.Select(TabularExporter.ToDictionary).ToList();
        rows.Should().HaveCount(2);
        rows[0]["Time"].Should().Be("2024-07-01 12:00:00Z");
        rows[0]["App"].Should().Be("chrome.exe");
        rows[0]["Value"].Should().Contain("bytes sent 3,000,000,000").And.Contain("bytes received not recorded",
            "an amount the database does not hold is not zero bytes");
        rows[1]["App"].Should().Be("id#99", "an id with no name still shows its number");
        (await File.ReadAllBytesAsync(path)).Should().Equal(before, "the evidence is only copied");
    }

    private void CreateDatabase(string path)
    {
        using var instance = new Instance("cinder-test");
        instance.Parameters.CreatePathIfNotExist = true;
        instance.Parameters.TempDirectory = instance.Parameters.SystemDirectory = instance.Parameters.LogFileDirectory = Path.Combine(_dir, "engine") + "\\";
        instance.Parameters.Recovery = false;
        instance.Init();
        using var session = new Session(instance);
        Api.JetCreateDatabase(session, path, null, out var db, CreateDatabaseGrbit.None);
        using (var tx = new Transaction(session))
        {
            Api.JetCreateTable(session, db, "SruDbIdMapTable", 1, 100, out var map);
            var type = Column(session, map, "IdType", JET_coltyp.UnsignedByte);
            var index = Column(session, map, "IdIndex", JET_coltyp.Long);
            var blob = Column(session, map, "IdBlob", JET_coltyp.LongBinary);
            using (var up = new Update(session, map, JET_prep.Insert))
            {
                Api.SetColumn(session, map, type, (byte)0);
                Api.SetColumn(session, map, index, 5);
                Api.SetColumn(session, map, blob, System.Text.Encoding.Unicode.GetBytes("chrome.exe\0"));
                up.Save();
            }
            Api.JetCloseTable(session, map);

            Api.JetCreateTable(session, db, "{973F5D5C-1D90-4944-BE8E-24B94231A174}", 1, 100, out var net);
            var time = Column(session, net, "TimeStamp", JET_coltyp.DateTime);
            var app = Column(session, net, "AppId", JET_coltyp.Long);
            var sent = Column(session, net, "BytesSent", JET_coltyp.Currency);
            Column(session, net, "BytesRecvd", JET_coltyp.Currency);
            foreach (var id in new[] { 5, 99 })
            {
                using var up = new Update(session, net, JET_prep.Insert);
                Api.SetColumn(session, net, time, new DateTime(2024, 7, 1, 12, 0, 0));
                Api.SetColumn(session, net, app, id);
                Api.SetColumn(session, net, sent, 3_000_000_000L);
                up.Save();
            }
            Api.JetCloseTable(session, net);
            tx.Commit(CommitTransactionGrbit.None);
        }
        Api.JetCloseDatabase(session, db, CloseDatabaseGrbit.None);
        Api.JetDetachDatabase(session, path);
    }

    private static JET_COLUMNID Column(Session session, JET_TABLEID table, string name, JET_coltyp type)
    {
        Api.JetAddColumn(session, table, name, new JET_COLUMNDEF { coltyp = type }, null, 0, out var id);
        return id;
    }
}
