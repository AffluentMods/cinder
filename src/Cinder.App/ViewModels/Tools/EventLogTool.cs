using System.Globalization;
using Cinder.App.Services;
using Cinder.Core.Evidence;

namespace Cinder.App.ViewModels.Tools;

// ===================== Event Log (.evtx) =====================

public sealed partial class EventLogTool
{
    private const int RowBudget = 100_000;

    protected override Task<ParseResult> ParseAsync(string evidencePath, CancellationToken ct) =>
        Task.Run(() => Parse(evidencePath, ct), ct);

    internal static ParseResult Parse(string path, CancellationToken ct, int budget = RowBudget)
    {
        var coverage = new ScanCompleteness();
        var rows = new List<object>(capacity: 8192);
        var truncated = RowBudgets.Take(EventLogText.Read(path, coverage, ct), budget, rows, rec => new
        {
            Time = rec.TimeCreated.ToString("u", CultureInfo.InvariantCulture),
            Channel = rec.Channel ?? "",
            Provider = rec.Provider ?? "",
            EventId = rec.EventId,
            Level = rec.Level ?? "",
            Computer = rec.Computer ?? "",
            User = EventLogText.User(rec),
            Description = EventLogText.Description(rec),
            // The values stored in the event: who, from where, which program. This is the event;
            // the description only says what kind it is.
            Data = EventLogText.Data(rec.Payload),
            RecordId = rec.EventRecordId,
        });
        return new ParseResult(rows, truncated, Completeness: coverage);
    }
}
