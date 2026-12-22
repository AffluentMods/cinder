using System.Globalization;

namespace Cinder.App.ViewModels.Tools;

// ===================== Event Log (.evtx) =====================

public sealed partial class EventLogTool
{
    private const int RowBudget = 100_000;

    protected override async Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct)
    {
        var rows = await Task.Run(() => Parse(evidencePath, ct), ct);
        return ParseResult.WithBudget(rows, RowBudget);
    }

    private static List<object> Parse(string path, CancellationToken ct)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var log = new evtx.EventLog(fs);
        var rows = new List<object>(capacity: 8192);
        foreach (var rec in log.GetEventRecords())
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= RowBudget) break;
            rows.Add(new
            {
                Time = rec.TimeCreated.ToString("u", CultureInfo.InvariantCulture),
                Channel = rec.Channel ?? "",
                Provider = rec.Provider ?? "",
                EventId = rec.EventId,
                Level = rec.Level ?? "",
                Computer = rec.Computer ?? "",
                User = rec.UserName ?? rec.UserId ?? "",
                Description = rec.MapDescription ?? "",
                RecordId = rec.EventRecordId,
            });
        }
        return rows;
    }
}
