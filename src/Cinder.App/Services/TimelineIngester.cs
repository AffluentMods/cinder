// =====================================================================================
// TimelineIngester — walks a triage folder and feeds every parseable artifact into a
// SuperTimeline. The result is the canonical Plaso-style cross-source chronology that
// examiners actually use day-to-day.
//
// Recognised sources (auto-detected by extension or filename):
//   evtx          — Windows event log: TimeCreated per record
//   prefetch      — .pf files: 8 LastRunTimes per program
//   lnk           — .lnk shortcuts: AccessedOn / WrittenOn / CreatedOn
//   ntuser        — NTUSER.DAT: UserAssist last-execution per program
//   browser       — Chromium/Edge/Firefox History sqlite: per-URL last_visit_time
//   email         — .eml/.msg/.mbox: Date: header (Received/Sent for .msg), one event per message
//   recyclebin    — $Recycle.Bin\<SID>\$I*: deletion timestamp + original path
//   usn / logfile — $UsnJrnl$J change records; $LogFile name events at $FILE_NAME creation
//
// Files of any other kind are not put on the timeline: a triage copy's own file times are
// usually those of the copying, not of the evidence. The Filesystem tool lists the times
// recorded inside an image.
//
// Whatever could not be read, was damaged or was past a limit goes into IngestStats.Completeness.
//
// Each event becomes a row in the existing SuperTimeline so the TimelineToolViewModel
// histogram + range filters work without any UI change.
// =====================================================================================

using System.Globalization;
using System.Text;
using Cinder.Artifacts;
using Cinder.Search;
using Microsoft.Data.Sqlite;
using MsgReader.Outlook;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Evidence;

namespace Cinder.App.Services;

public static class TimelineIngester
{
    /// <summary>Walks <paramref name="folder"/> recursively, parsing every artifact and
    /// appending one or more <see cref="TimelineEvent"/>s to <paramref name="timeline"/>.
    /// Returns per-source ingestion counts. Honours <paramref name="ct"/>.</summary>
    public static async Task<IngestStats> IngestAsync(
        SuperTimeline timeline,
        string folder,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        var stats = new IngestStats();
        if (!Directory.Exists(folder))
        {
            return stats;
        }
        await IngestFilesAsync(timeline, EvidenceFolder.Files(folder, stats.Completeness, ct), stats, progress, ct).ConfigureAwait(false);
        return stats;
    }

    /// <summary>
    /// The ingest itself, over files a caller has already listed, so a scan that also reads the
    /// files in other ways walks the evidence once and counts an unread folder once.
    /// </summary>
    internal static async Task IngestFilesAsync(
        SuperTimeline timeline, IEnumerable<string> files, IngestStats stats, IProgress<string>? progress, CancellationToken ct)
    {
        await Task.Run(() =>
        {
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                var lower = Path.GetFileName(file).ToLowerInvariant();
                var ext = Path.GetExtension(lower);

                try
                {
                    if (ext == ".evtx")
                    {
                        IngestEvtx(timeline, file, stats, ct);
                        progress?.Report($"evtx: {Path.GetFileName(file)}");
                    }
                    else if (ext == ".pf")
                    {
                        IngestPrefetch(timeline, file, stats);
                    }
                    else if (ext == ".lnk")
                    {
                        IngestLnk(timeline, file, stats);
                    }
                    else if (lower == "ntuser.dat" || lower == "usrclass.dat")
                    {
                        IngestNtuser(timeline, file, stats);
                        progress?.Report($"ntuser: {file}");
                    }
                    else if (lower == "history" || lower == "places.sqlite")
                    {
                        IngestBrowserHistory(timeline, file, stats, ct);
                        progress?.Report($"browser: {file}");
                    }
                    else if (ext == ".eml" || ext == ".msg" || ext == ".mbox")
                    {
                        IngestEmail(timeline, file, stats, ct);
                        if (ext == ".mbox")
                        {
                            progress?.Report($"mbox: {file}");
                        }
                    }
                    else if (lower.StartsWith("$i", StringComparison.Ordinal) &&
                             file.Contains("$Recycle.Bin", StringComparison.OrdinalIgnoreCase))
                    {
                        IngestRecycleBin(timeline, file, stats);
                    }
                    else if (lower == "$j" || lower.EndsWith("$usnjrnl$j", StringComparison.Ordinal) || lower == "$usnjrnl:$j")
                    {
                        // KAPE and most triage tools export the change journal as $Extend\$UsnJrnl$J.
                        IngestUsnJournal(timeline, file, stats, ct);
                        progress?.Report($"usn: {file}");
                    }
                    else if (lower == "$logfile")
                    {
                        IngestLogFile(timeline, file, stats, ct);
                        progress?.Report($"logfile: {file}");
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    stats.Fail(file, ex);
                }
            }
            timeline.Sort();
        }, ct).ConfigureAwait(false);
    }

    // ----- Per-source parsers --------------------------------------------------

    /// <summary>Most characters of one event's data put on the timeline. The Event log tool shows all of it.</summary>
    internal const int MaxEventData = 4_096;

    private static void IngestEvtx(SuperTimeline timeline, string path, IngestStats stats, CancellationToken ct)
    {
        var src = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        var shortened = 0;
        try
        {
            foreach (var rec in EventLogText.Read(path, stats.Completeness, ct))
            {
                var what = EventLogText.Description(rec);
                var data = EventLogText.Data(rec.Payload);
                if (data.Length > MaxEventData)
                {
                    data = data[..MaxEventData] + "…";
                    shortened++;
                }
                var summary = new StringBuilder($"[{rec.Channel}] {rec.Provider} EventID={rec.EventId}");
                if (what.Length > 0)
                {
                    summary.Append(": ").Append(what);
                }
                if (data.Length > 0)
                {
                    summary.Append(" | ").Append(data);
                }
                timeline.Add(new Synth($"evtx.{src}", EventLogText.User(rec) is { Length: > 0 } user ? user : null, rec.TimeCreated, summary.ToString()));
                stats.Evtx++;
            }
        }
        finally
        {
            if (shortened > 0)
            {
                stats.Completeness.Add(ScanGapKind.LimitReached, Path.GetFileName(path),
                    $"the data of {shortened:N0} event{(shortened == 1 ? "" : "s")} was cut at {MaxEventData:N0} characters on the timeline; the Event log tool shows it in full");
            }
        }
    }

    /// <summary>No single journal contributes more than this many events. What is left out is counted and reported.</summary>
    private const int MaxJournalEvents = 2_000_000;

    /// <summary>
    /// Every change-journal record becomes an event. Reason flags are kept in the summary so
    /// "FILE_CREATE" and "FILE_DELETE" are filterable text, and the MFT reference ties the
    /// event to a record even after the file is gone.
    /// </summary>
    internal static void IngestUsnJournal(SuperTimeline timeline, string path, IngestStats stats, CancellationToken ct, int cap = MaxJournalEvents)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            // A rolled-over journal on a busy volume can be larger than memory. It is written
            // oldest first, so when it has to be cut the newest records are the ones to keep.
            var newest = new Queue<Cinder.Filesystems.UsnRecord>();
            var dropped = 0;
            // The token goes into the parser: a multi-gigabyte $J must stop when asked, not
            // when its last record has been read.
            foreach (var r in Cinder.Filesystems.UsnJournal.Parse(fs, ct))
            {
                if (r.Timestamp == DateTimeOffset.MinValue) continue;
                newest.Enqueue(r);
                if (newest.Count > cap)
                {
                    newest.Dequeue();
                    dropped++;
                }
            }
            foreach (var r in newest)
            {
                timeline.Add(new Synth("ntfs.usn", null, r.Timestamp,
                    $"{r.ReasonText}: {r.FileName} (MFT {r.MftIndex}-{r.MftSequence}, parent {r.ParentMftIndex})"));
                stats.Usn++;
            }
            stats.SkipMany(dropped, Path.GetFileName(path), $"only the newest {cap:N0} records were added");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    /// <summary>
    /// $LogFile records carry no time of their own; the only clocks in them are the $FILE_NAME
    /// timestamps inside file-record and index-entry payloads. A record that initialises a
    /// file record or adds a directory entry therefore yields one event at that name's
    /// creation time — "this name existed, with this MFT record, and was created then" — which
    /// is the one $LogFile fact that outlives both the MFT record and the USN journal. Stale
    /// (circular-slack) records are included and labelled, since they are why the log is read.
    /// </summary>
    internal static void IngestLogFile(SuperTimeline timeline, string path, IngestStats stats, CancellationToken ct, int cap = MaxJournalEvents)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
            var n = 0;
            var dropped = 0;
            foreach (var r in Cinder.Filesystems.NtfsLogFile.Parse(fs, ct: ct))
            {
                if (r.FileName is null || r.Created is null) continue;
                if (r.RedoOp is not (0x02 or 0x0C or 0x0E) && r.UndoOp is not (0x0C or 0x0E)) continue;
                if (++n > cap)
                {
                    dropped++;
                    continue;
                }
                var verb = r.RedoOp switch
                {
                    0x02 => "file record initialised",
                    0x0C or 0x0E => "directory entry added",
                    _ => "directory entry removed",
                };
                var mft = r.MftRecordNumber is { } m ? $" (MFT {m}, parent {r.ParentMftRecord})" : "";
                var stale = r.IsStale ? " [stale slack]" : "";
                timeline.Add(new Synth("ntfs.logfile", null, r.Created.Value,
                    $"{verb}: {r.FileName}{mft}; $FILE_NAME created {r.Created:u}, LSN {r.Lsn}{stale}"));
                stats.LogFile++;
            }
            stats.SkipMany(dropped, Path.GetFileName(path), $"only the first {cap:N0} events were added");
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    private static void IngestPrefetch(SuperTimeline timeline, string path, IngestStats stats)
    {
        try
        {
            var pf = Prefetch.PrefetchFile.Open(path);
            if (pf is null) return;
            var name = pf.Header.ExecutableFilename ?? Path.GetFileNameWithoutExtension(path);
            foreach (var t in pf.LastRunTimes)
            {
                if (LnkTool.Time(t) is null) continue;   // an empty slot, not a run
                timeline.Add(new Synth("prefetch", null, t, $"Executed: {name}"));
                stats.Prefetch++;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    private static void IngestLnk(SuperTimeline timeline, string path, IngestStats stats)
    {
        try
        {
            var l = Lnk.Lnk.LoadFile(path);
            if (l is null) return;
            var name = Path.GetFileName(path);
            var target = l.LocalPath ?? l.CommonPath ?? "(target unknown)";

            // An unset header time is stored as zero, which reads as 1601: not an event.
            void Add(string source, DateTimeOffset when, string what)
            {
                if (LnkTool.Time(when) is { } t)
                {
                    timeline.Add(new Synth(source, null, t, $".lnk target {what}: {target} (from {name})"));
                }
            }
            Add("lnk.created", l.Header.TargetCreationDate, "created");
            Add("lnk.modified", l.Header.TargetModificationDate, "modified");
            Add("lnk.accessed", l.Header.TargetLastAccessedDate, "accessed");
            stats.Lnk++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    private static void IngestNtuser(SuperTimeline timeline, string path, IngestStats stats)
    {
        try
        {
            var opened = HiveReader.Load(path);
            opened.AddGapsTo(stats.Completeness, path);
            var hive = opened.Hive;
            var ua = hive.GetKey(@"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist");
            if (ua is null) return;
            foreach (var guidSub in ua.SubKeys)
            {
                var count = guidSub.SubKeys.FirstOrDefault(s => s.KeyName == "Count");
                if (count is null) continue;
                foreach (var v in count.Values)
                {
                    if (UserAssistLastRun(v.ValueDataRaw) is not { } when) continue;
                    var name = Rot13(v.ValueName ?? "");
                    timeline.Add(new Synth("registry.userassist", null, when,
                        $"UserAssist: {name}"));
                    stats.UserAssist++;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    /// <summary>
    /// Reads URL visits from a Chromium-family <c>History</c> or a Firefox <c>places.sqlite</c>,
    /// through the same private copy and the same reader as the Browser history tool, so the two
    /// cannot disagree about a file.
    /// </summary>
    internal static void IngestBrowserHistory(
        SuperTimeline timeline, string path, IngestStats stats, CancellationToken ct, string? stagingRoot = null,
        int limit = BrowserHistoryTool.PerDatabaseLimit)
    {
        var name = Path.GetFileName(path);
        try
        {
            using var staged = new StagedDatabase(path, stats.Completeness, stagingRoot);
            var more = BrowserHistoryTool.ReadVisits(staged, limit, ct, visit =>
            {
                // One row with a nonsense timestamp must cost one row, not the rest of the file.
                if (visit.RawTime == 0)
                {
                    return;   // an address that was never visited, such as a bookmark
                }
                if (visit.LastVisit is not { } when)
                {
                    stats.Skip($"{name}: visit to {visit.Url} has an out-of-range timestamp ({visit.RawTime})", path);
                    return;
                }
                timeline.Add(new Synth("browser.history", null, when,
                    string.IsNullOrEmpty(visit.Title) ? visit.Url : $"{visit.Title} — {visit.Url}"));
                stats.Browser++;
            });
            if (more)
            {
                stats.Completeness.Add(ScanGapKind.LimitReached, path, $"holds more than {limit:N0} addresses; only the most recent {limit:N0} were read");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    /// <summary>How much of an .eml is read to find its headers. Bodies and attachments are not loaded.</summary>
    private const int MaxHeaderChars = 1 << 18;

    /// <summary>No single mailbox contributes more than this many events.</summary>
    private const int MaxMessagesPerMailbox = 2_000_000;

    private static void IngestEmail(SuperTimeline timeline, string path, IngestStats stats, CancellationToken ct)
    {
        try
        {
            if (path.EndsWith(".eml", StringComparison.OrdinalIgnoreCase))
            {
                // A triage folder can hold a hundred thousand .eml files; rent the block
                // rather than allocate one per message.
                Dictionary<string, string> headers;
                var block = System.Buffers.ArrayPool<char>.Shared.Rent(MaxHeaderChars);
                try
                {
                    int read;
                    using (var reader = new StreamReader(path))
                    {
                        read = reader.ReadBlock(block, 0, MaxHeaderChars);
                    }
                    headers = ReadHeaders(new StringReader(new string(block, 0, read)));
                }
                finally
                {
                    System.Buffers.ArrayPool<char>.Shared.Return(block);
                }
                AddMessage(timeline, stats, path,
                    headers.GetValueOrDefault("Date"), headers.GetValueOrDefault("From"), headers.GetValueOrDefault("Subject"));
            }
            else if (path.EndsWith(".mbox", StringComparison.OrdinalIgnoreCase))
            {
                // One event per message, streamed: an mbox is routinely gigabytes.
                using var reader = new StreamReader(path);
                var n = 0;
                foreach (var headers in Cinder.App.ViewModels.Tools.MboxHeaderReader.ReadMessages(reader, ct))
                {
                    AddMessage(timeline, stats, path,
                        headers.GetValueOrDefault("Date"), headers.GetValueOrDefault("From"), headers.GetValueOrDefault("Subject"));
                    if (++n >= MaxMessagesPerMailbox)
                    {
                        stats.Completeness.Add(ScanGapKind.LimitReached, Path.GetFileName(path), $"stopped after the first {MaxMessagesPerMailbox:N0} messages");
                        break;
                    }
                }
            }
            else if (path.EndsWith(".msg", StringComparison.OrdinalIgnoreCase))
            {
                using var msg = new Storage.Message(path);
                var date = msg.ReceivedOn ?? msg.SentOn;
                if (date.HasValue)
                {
                    timeline.Add(new Synth("email", msg.Sender?.Email, date.Value,
                        $"Email: {msg.Subject} (from {msg.Sender?.DisplayName ?? "?"})"));
                    stats.Email++;
                }
                else
                {
                    stats.Skip($"{Path.GetFileName(path)}: message has no sent or received date");
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    /// <summary>Adds one message to the timeline, or counts it as skipped when it cannot be placed in time.</summary>
    private static void AddMessage(SuperTimeline timeline, IngestStats stats, string path, string? date, string? from, string? subject)
    {
        if (ParseMailDate(date) is not { } when)
        {
            stats.Skip(string.IsNullOrWhiteSpace(date)
                ? $"{Path.GetFileName(path)}: message has no Date header"
                : $"{Path.GetFileName(path)}: unreadable Date header \"{date}\"");
            return;
        }
        timeline.Add(new Synth("email", from, when,
            $"Email: {(string.IsNullOrWhiteSpace(subject) ? "(no subject)" : subject)} (from {from ?? "?"})"));
        stats.Email++;
    }

    /// <summary>
    /// Reads one RFC 5322 header block (up to the first blank line). A line starting with a
    /// space or tab continues the header before it; the first occurrence of a header wins.
    /// </summary>
    internal static Dictionary<string, string> ReadHeaders(TextReader reader)
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string? last = null;
        string? line;
        while ((line = reader.ReadLine()) is not null && line.Length > 0)
        {
            if (line[0] is ' ' or '\t')
            {
                if (last is not null)
                {
                    headers[last] = (headers[last] + " " + line.Trim()).Trim();
                }
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                last = null;
                continue;
            }
            var name = line[..colon].Trim();
            if (headers.TryAdd(name, line[(colon + 1)..].Trim()))
            {
                last = name;
            }
            else
            {
                last = null;   // a repeated header: keep the first, and its continuation lines with it
            }
        }
        return headers;
    }

    /// <summary>Zone names RFC 5322 still allows in a Date header (obs-zone) that .NET does not know.</summary>
    private static readonly Dictionary<string, string> ObsoleteZones = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UT"] = "+0000",
        ["UTC"] = "+0000",
        ["Z"] = "+0000",
        ["EST"] = "-0500",
        ["EDT"] = "-0400",
        ["CST"] = "-0600",
        ["CDT"] = "-0500",
        ["MST"] = "-0700",
        ["MDT"] = "-0600",
        ["PST"] = "-0800",
        ["PDT"] = "-0700",
    };

    /// <summary>
    /// Parses a mail <c>Date:</c> value. Handles what real headers contain and
    /// <see cref="DateTimeOffset.TryParse(string, IFormatProvider, DateTimeStyles, out DateTimeOffset)"/>
    /// alone does not: a trailing comment — <c>Tue, 3 Jun 2025 10:00:00 +0000 (UTC)</c> is what
    /// most mail servers write — and the obsolete named zones.
    /// </summary>
    internal static DateTimeOffset? ParseMailDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        // Comments are parenthesised and may nest; they carry no information the offset lacks.
        var sb = new StringBuilder(value.Length);
        var depth = 0;
        foreach (var c in value)
        {
            if (c == '(')
            {
                depth++;
            }
            else if (c == ')')
            {
                depth = Math.Max(0, depth - 1);
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }
        var text = string.Join(' ', sb.ToString().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length == 0)
        {
            return null;
        }

        const DateTimeStyles Styles = DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces;
        if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, Styles, out var parsed))
        {
            return parsed;
        }
        var lastSpace = text.LastIndexOf(' ');
        if (lastSpace > 0 && ObsoleteZones.TryGetValue(text[(lastSpace + 1)..], out var offset) &&
            DateTimeOffset.TryParse(text[..lastSpace] + " " + offset, CultureInfo.InvariantCulture, Styles, out parsed))
        {
            return parsed;
        }
        return null;
    }

    private static void IngestRecycleBin(SuperTimeline timeline, string path, IngestStats stats)
    {
        try
        {
            var (origPath, _, deleted) = RecycleBinTool.ReadIFile(path);
            if (deleted is not { } when)
            {
                stats.Skip($"{Path.GetFileName(path)}: deletion time is out of range", path);
                return;
            }
            // Owning user SID from the parent folder name (S-1-5-21-...)
            var sid = Path.GetFileName(Path.GetDirectoryName(path) ?? "");
            timeline.Add(new Synth("recyclebin", sid.StartsWith("S-1-", StringComparison.Ordinal) ? sid : null,
                when, $"Deleted: {origPath}"));
            stats.RecycleBin++;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { stats.Fail(path, ex); }
    }

    // ----- Timestamps ----------------------------------------------------------

    /// <summary>The largest FILETIME <see cref="DateTime"/> can represent (9999-12-31).</summary>
    private const long MaxFileTime = 2_650_467_743_999_999_999L;

    /// <summary>A Windows FILETIME (100 ns ticks since 1601-01-01 UTC), or null when it is zero ("never") or out of range.</summary>
    internal static DateTimeOffset? FromFileTime(long fileTime) =>
        fileTime is <= 0 or > MaxFileTime
            ? null
            : new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime), TimeSpan.Zero);

    /// <summary>Chromium / WebKit time: microseconds since 1601-01-01 UTC.</summary>
    internal static DateTimeOffset? FromWebKitMicroseconds(long microseconds) =>
        microseconds is <= 0 or > MaxFileTime / 10 ? null : FromFileTime(microseconds * 10);

    /// <summary>Firefox PRTime: microseconds since the Unix epoch.</summary>
    internal static DateTimeOffset? FromUnixMicroseconds(long microseconds)
    {
        var milliseconds = microseconds / 1000;
        return milliseconds is < -62_135_596_800_000 or > 253_402_300_799_999
            ? null
            : DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
    }

    /// <summary>
    /// Last-run time from a UserAssist <c>Count</c> value (Windows 7 and later: 72 bytes, with
    /// the FILETIME at offset 60). Null when the entry has never been run or the data is short.
    ///
    /// <para>The only bounds are "not zero" and "representable". An earlier upper bound of
    /// 9,999,999,999,999,999 sat a factor of ten below every FILETIME since 1632 — today's are
    /// about 1.3 × 10^17 — so it rejected every real entry and this source produced nothing.</para>
    /// </summary>
    internal static DateTimeOffset? UserAssistLastRun(byte[]? data) =>
        data is { Length: >= 68 } ? FromFileTime(BitConverter.ToInt64(data, 60)) : null;

    // ----- Helpers -------------------------------------------------------------

    private static string Rot13(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
        {
            if (c >= 'A' && c <= 'Z') sb.Append((char)((c - 'A' + 13) % 26 + 'A'));
            else if (c >= 'a' && c <= 'z') sb.Append((char)((c - 'a' + 13) % 26 + 'a'));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    private sealed record Synth(string Source, string? User, DateTimeOffset? Timestamp, string Summary)
        : ArtifactBase(Source, User, Timestamp, Summary);
}
public sealed class IngestStats
{
    public int Evtx;
    public int Prefetch;
    public int Lnk;
    public int UserAssist;
    public int Browser;
    public int Email;
    public int RecycleBin;
    public int Usn;
    public int LogFile;
    public int Errors;
    public string? LastError;

    /// <summary>Everything the ingest passed over: unread folders and files, damage, and limits.</summary>
    public ScanCompleteness Completeness { get; } = new();

    /// <summary>Files the caller has already recorded as unread, so they are not counted a second time.</summary>
    internal IReadOnlySet<string>? KnownUnread { get; init; }

    /// <summary>
    /// Records that were read but could not be put on the timeline — a message with no usable
    /// date, a visit with an impossible timestamp. They are not
    /// errors (the file parsed), but the examiner must be told the timeline is short by this many.
    /// </summary>
    public int Skipped;
    public string? LastSkipReason;

    public int Total =>
        Evtx + Prefetch + Lnk + UserAssist + Browser + Email + RecycleBin + Usn + LogFile;

    /// <param name="reason">Why the record is not on the timeline.</param>
    /// <param name="damagedIn">The file, when the reason is a value that cannot be right rather than one that is absent.</param>
    internal void Skip(string reason, string? damagedIn = null)
    {
        Skipped++;
        LastSkipReason = reason;
        if (damagedIn is not null)
        {
            Completeness.Add(ScanGapKind.Damaged, damagedIn, reason);
        }
    }

    /// <summary>Records of one file that a limit left out.</summary>
    internal void SkipMany(int count, string file, string reason)
    {
        if (count > 0)
        {
            Skipped += count;
            LastSkipReason = $"{file}: {reason}";
            Completeness.Add(ScanGapKind.LimitReached, file, $"{reason}, {count:N0} were not");
        }
    }

    internal void Fail(string path, Exception ex)
    {
        Errors++;
        LastError = $"{Path.GetFileName(path)}: {ex.Message}";
        if (KnownUnread?.Contains(path) != true)
        {
            Completeness.Add(ScanGapKind.UnreadFile, path, ex.Message);
        }
    }

    public override string ToString()
    {
        var text = $"evtx={Evtx} pf={Prefetch} lnk={Lnk} userassist={UserAssist} browser={Browser} email={Email} recycle={RecycleBin} usn={Usn} logfile={LogFile} errors={Errors} skipped={Skipped}";
        if (Skipped > 0 && LastSkipReason is not null)
        {
            text += $" (last skipped: {LastSkipReason})";
        }
        if (Errors > 0 && LastError is not null)
        {
            text += $" (last error: {LastError})";
        }
        return text;
    }
}
