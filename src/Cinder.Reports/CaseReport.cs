using System.Globalization;
using System.Text;
using System.Text.Json;
using Cinder.Core.Cases;
using Cinder.Core.Custody;

namespace Cinder.Reports;

/// <summary>
/// What a report says about a case on its own authority: the exhibits made from its bookmarks,
/// the state of its custody log, and what the recorded tool runs did not cover. The app and
/// the command line both build from here, so the two reports cannot disagree.
/// </summary>
public sealed class CaseReport
{
    /// <summary>Rows of the custody log printed in full. Past this the report says how many it left out.</summary>
    internal const int MaxLogRows = 1000;

    private CaseReport(Case @case, IReadOnlyList<Bookmark> bookmarks, IReadOnlyList<CustodyEntry> entries, CustodyCheck custody)
    {
        Case = @case;
        Bookmarks = bookmarks;
        Entries = entries;
        Custody = custody;
    }

    public Case Case { get; }
    public IReadOnlyList<Bookmark> Bookmarks { get; }
    public IReadOnlyList<CustodyEntry> Entries { get; }
    public CustodyCheck Custody { get; }

    /// <summary>
    /// Reads the case. Anything that cannot be read is thrown: a report that quietly left out
    /// its exhibits would look finished.
    /// </summary>
    public static async Task<CaseReport> ReadAsync(CaseStore store, string? keyPath = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        var log = new CustodyLog(store);
        var @case = await new CaseService(store, log).GetFirstAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("The file has no case in it.");
        var bookmarks = await new BookmarkStore(store).ListAsync(@case.Id, ct).ConfigureAwait(false);
        var custody = await new CustodySigner(store, keyPath).CheckAsync(@case.Id, ct: ct).ConfigureAwait(false);
        var entries = await log.ListAsync(@case.Id, ct).ConfigureAwait(false);
        return new CaseReport(@case, bookmarks, entries, custody);
    }

    /// <summary>Adds an "Exhibits" section with one exhibit per bookmark, or nothing when there are none.</summary>
    public void AddExhibits(ReportBuilder report)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (Bookmarks.Count == 0)
        {
            return;
        }
        var body = $"{Count(Bookmarks.Count, "finding")} bookmarked during examination, in the order they were recorded.";
        var changed = Bookmarks.Count(b => BookmarkCheck.Check(b, Entries) is BookmarkState.Changed or BookmarkState.NotLogged);
        if (changed > 0)
        {
            body += $" **{Count(changed, "exhibit")} below {(changed == 1 ? "does" : "do")} not match the custody log** and {(changed == 1 ? "is" : "are")} marked.";
        }
        report.AddSection("Exhibits", body, Bookmarks.Select((b, i) => ToExhibit(b, i + 1)));
    }

    private Exhibit ToExhibit(Bookmark b, int ordinal)
    {
        var fields = new List<ReportField>();
        if (!string.IsNullOrWhiteSpace(b.Note))
        {
            fields.Add(new ReportField("Note", b.Note.Trim()));
        }
        fields.AddRange(RowFields(b.RowJson));
        fields.Add(new ReportField("Tool", b.Tool));
        fields.Add(new ReportField("Integrity", BookmarkCheck.Check(b, Entries) switch
        {
            BookmarkState.Matches => "Matches what the custody log recorded when it was bookmarked.",
            BookmarkState.Changed => "DOES NOT MATCH the custody log. The bookmark was changed after it was recorded.",
            BookmarkState.NotLogged => "NOT IN THE CUSTODY LOG. Nothing records this bookmark being made.",
            _ => "The custody log records the bookmark, but not its values, so a change to them would not show.",
        }));
        return new Exhibit(
            Id: string.Create(CultureInfo.InvariantCulture, $"EX-{ordinal:D4}"),
            Title: b.Title,
            Kind: ExhibitKind.ArtifactSet,
            Description: null,
            FilePath: b.EvidencePath,
            FileSize: null,
            Sha256: null,
            Examiner: b.Examiner,
            CapturedUtc: b.CreatedUtc,
            Fields: fields);
    }

    private static IEnumerable<ReportField> RowFields(string rowJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rowJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return [.. doc.RootElement.EnumerateObject()
                    .Select(p => new ReportField(p.Name, Text(p.Value)))
                    .Where(f => f.Value.Length > 0)];
            }
        }
        catch (JsonException) { }
        return [new ReportField("Row", rowJson)];
    }

    /// <summary>
    /// Adds "What was not covered": every recorded run that left part of the evidence out. It is
    /// always added, because its absence would read as "everything was covered".
    /// </summary>
    public void AddCoverage(ReportBuilder report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var runs = 0;
        var rows = new List<IReadOnlyList<string>>();
        foreach (var e in Entries)
        {
            if (e.Action is not (CustodyAction.ParserRan or CustodyAction.EvidenceImaged or CustodyAction.EvidenceHashed)
                || Read(e.DetailsJson) is not { } d)
            {
                continue;
            }
            runs++;
            var gaps = DescribeGaps(d);
            if (gaps.Count > 0)
            {
                rows.Add([e.Sequence.ToString(CultureInfo.InvariantCulture), ToolOf(e, d), EvidenceOf(d), string.Join("\n", gaps)]);
            }
        }

        var body = runs == 0
            ? "The custody log records no tool runs, so this report cannot say what was examined."
            : rows.Count == 0
                ? $"The custody log records {Count(runs, "run")} against evidence, and none of them recorded leaving anything out. Runs made with earlier versions of Cinder did not always record it."
                : $"The custody log records {Count(runs, "run")} against evidence. {(rows.Count == 1 ? "This one" : $"These {rows.Count}")} did not cover all of it, so something missing from this report may still be in the evidence.";
        report.AddSection("What was not covered", body,
            tables: rows.Count == 0 ? null : [new ReportTable("Incomplete runs", ["Entry", "Tool", "Evidence", "What was left out"], rows)]);
    }

    /// <summary>Everything a run's custody details say it passed over, one sentence each.</summary>
    private static List<string> DescribeGaps(JsonElement d)
    {
        var gaps = new List<string>();
        if (Find(d, "Coverage") is { ValueKind: JsonValueKind.Object } coverage
            && !(Find(coverage, "Complete") is { ValueKind: JsonValueKind.True }))
        {
            if (Find(coverage, "Counts") is { ValueKind: JsonValueKind.Object } counts)
            {
                foreach (var c in counts.EnumerateObject().Where(c => c.Name != "LinkNotFollowed" && c.Value.ValueKind == JsonValueKind.Number))
                {
                    var n = c.Value.GetInt64();
                    gaps.Add(c.Name switch
                    {
                        "UnreadFolder" => Count(n, "folder") + " could not be opened",
                        "UnreadFile" => Count(n, "file") + " could not be read",
                        "UnreadVolume" => Count(n, "volume") + " could not be read",
                        "Damaged" => Count(n, "damaged part") + " skipped",
                        "LimitReached" => Count(n, "limit") + " reached",
                        _ => $"{c.Name}: {ReportText.Number(n)}",
                    });
                }
            }
            if (Find(coverage, "Examples") is { ValueKind: JsonValueKind.Array } examples)
            {
                var named = examples.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object && Text(Find(x, "Kind")) != "LinkNotFollowed").ToList();
                gaps.AddRange(named.Take(10).Select(x => $"{Text(Find(x, "What"))}: {Text(Find(x, "Reason"))}"));
                if (named.Count > 10)
                {
                    gaps.Add("More are named in the custody log.");
                }
            }
        }
        if (gaps.Count == 0 && Find(d, "Truncated") is { ValueKind: JsonValueKind.True })
        {
            gaps.Add(Find(d, "Rows") is { ValueKind: JsonValueKind.Number } rows
                ? $"The result was cut short at {ReportText.Number(rows.GetInt64())} rows"
                : "The result was cut short");
        }
        if (Find(d, "StoppedEarly") is { ValueKind: JsonValueKind.True })
        {
            gaps.Add("The scan stopped before the end of the evidence");
        }
        if (Find(d, "Complete") is { ValueKind: JsonValueKind.False })
        {
            gaps.Add("The image was not finished" + (Text(Find(d, "Error")) is { Length: > 0 } error ? ": " + error : ""));
        }
        foreach (var (name, what) in new[] { ("BadSectors", "bad sector"), ("SourceDamagedChunks", "damaged chunk"), ("DamagedChunks", "damaged chunk"), ("DamagedChunkCount", "damaged chunk") })
        {
            if (Find(d, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt64(out var count) && count > 0)
            {
                gaps.Add(Count(count, what) + " in the source");
            }
        }
        return gaps;
    }

    /// <summary>
    /// Adds "Chain of custody": whether the log holds and how far that can be relied on, the
    /// hashes recorded for the evidence, the signatures, and the log itself.
    /// </summary>
    public void AddCustody(ReportBuilder report)
    {
        ArgumentNullException.ThrowIfNull(report);
        static string E(string? s) => ReportMarkdown.EscapeInline(s);

        var body = new StringBuilder();
        body.AppendLine($"- **Case file:** {E(Case.Name)}, created by {E(Case.Examiner)} on {ReportText.Utc(Case.CreatedUtc)}");
        body.AppendLine($"- **Case ID:** {Case.Id:D}");
        body.AppendLine(Custody.Chain.Ok
            ? $"- **Log:** {Count(Custody.Chain.EntriesChecked, "entry", "entries")}, each linked to the one before it by its hash, and all of them check out."
            : Custody.Chain.FirstBrokenSequence is { } at
                ? $"- **Log:** **DOES NOT CHECK OUT.** It breaks at entry {at}. {E(Custody.Chain.Reason)}"
                : $"- **Log:** **DOES NOT CHECK OUT.** {E(Custody.Chain.Reason)}");
        if (Custody.Limits() is { Length: > 0 } limits)
        {
            body.AppendLine($"- **Limits:** {E(limits)}");
        }
        foreach (var missing in Custody.Missing)
        {
            body.AppendLine($"- **MISSING:** {E(missing)}");
        }
        if (Entries.Count > 0)
        {
            body.AppendLine($"- **Last entry:** {Entries[^1].Sequence}, hash {E(Entries[^1].EntryHash)}");
        }

        var tables = new List<ReportTable>();
        var hashes = Entries.Where(e => e.Action is CustodyAction.EvidenceHashed or CustodyAction.EvidenceImaged)
            .Select(HashRow).OfType<IReadOnlyList<string>>().ToList();
        if (hashes.Count > 0)
        {
            tables.Add(new ReportTable("Evidence hashes", ["Entry", "Evidence", "Hashes", "Result"], hashes));
        }
        if (Custody.Attestations.Count > 0)
        {
            tables.Add(new ReportTable("Signatures", ["Entry signed", "By", "Signed", "Key", "Result"],
            [
                .. Custody.Attestations.Select(a => (IReadOnlyList<string>)
                [
                    a.Attestation.Sequence.ToString(CultureInfo.InvariantCulture),
                    a.Attestation.Examiner,
                    ReportText.Utc(a.Attestation.SignedUtc) + (a.Timestamp is { SignatureValid: true, Time: { } t }
                        ? $"\ntimestamped {ReportText.Utc(t)} by {a.Timestamp.TsaSubject}" : ""),
                    a.Attestation.KeyFingerprint,
                    (a.Ok ? "Holds" : CustodyCheck.IsWrong(a) ? "DOES NOT HOLD: " + a.Reason : "Not confirmed: " + a.Reason)
                        + (a.ClockNote is { } note ? "\nNote: " + note : ""),
                ]),
            ]));
        }

        if (Entries.Count > MaxLogRows)
        {
            body.AppendLine();
            body.AppendLine($"The table below has the last {MaxLogRows} of {ReportText.Number(Entries.Count)} entries. The earlier {ReportText.Number(Entries.Count - MaxLogRows)} are in the case file only.");
        }
        tables.Add(new ReportTable("Custody log", ["Entry", "Time", "Examiner", "Action", "Details"],
        [
            .. Entries.TakeLast(MaxLogRows).Select(e => (IReadOnlyList<string>)
            [
                e.Sequence.ToString(CultureInfo.InvariantCulture),
                e.TimestampReadable ? ReportText.Utc(e.TimestampUtc) : "unreadable",
                e.Examiner,
                e.Action,
                DetailText(e.DetailsJson),
            ]),
        ]));
        report.AddSection("Chain of custody", body.ToString(), tables: tables);
    }

    private static IReadOnlyList<string>? HashRow(CustodyEntry e)
    {
        if (Read(e.DetailsJson) is not { } d)
        {
            return null;
        }
        var hashes = new List<string>();
        foreach (var (name, label) in new[]
        {
            ("Md5", "MD5"), ("ComputedMd5", "MD5"), ("Sha1", "SHA-1"), ("ComputedSha1", "SHA-1"),
            ("Sha256", "SHA-256"), ("ComputedSha256", "SHA-256"), ("Blake3", "BLAKE3"),
        })
        {
            if (Text(Find(d, name)) is { Length: > 0 } hash)
            {
                hashes.Add($"{label} {hash}");
            }
        }
        if (hashes.Count == 0)
        {
            return null;
        }
        var result = Text(Find(d, "Verdict"));
        if (result.Length == 0)
        {
            result = e.Action == CustodyAction.EvidenceImaged ? "Imaged" : "Hashed";
        }
        return [e.Sequence.ToString(CultureInfo.InvariantCulture), EvidenceOf(d), string.Join("\n", hashes), result];
    }

    private static string ToolOf(CustodyEntry e, JsonElement d) =>
        Text(Find(d, "Tool")) is { Length: > 0 } tool ? tool
        : e.Action == CustodyAction.EvidenceImaged ? "imaging"
        : e.Action == CustodyAction.EvidenceHashed ? "verification" : e.Action;

    private static string EvidenceOf(JsonElement d)
    {
        foreach (var name in new[] { "Evidence", "Source", "Image", "Path", "Folder", "Input", "SourcePath" })
        {
            if (Text(Find(d, name)) is { Length: > 0 } evidence)
            {
                return evidence;
            }
        }
        return "";
    }

    /// <summary>The details as "Name: value" lines. A nested object is left as JSON.</summary>
    private static string DetailText(string json)
    {
        if (Read(json) is not { } d)
        {
            return json;
        }
        return string.Join("\n", d.EnumerateObject().Select(p => (p.Name, Value: Text(p.Value)))
            .Where(p => p.Value.Length > 0).Select(p => $"{p.Name}: {p.Value}"));
    }

    private static JsonElement? Read(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static JsonElement? Find(JsonElement d, string name) => d.TryGetProperty(name, out var v) ? v : null;

    private static string Text(JsonElement? value) => value switch
    {
        null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => "",
        { ValueKind: JsonValueKind.String } v => v.GetString() ?? "",
        { ValueKind: JsonValueKind.True } => "yes",
        { ValueKind: JsonValueKind.False } => "no",
        { } v => v.GetRawText(),
    };

    private static string Count(long n, string one, string? many = null) =>
        $"{ReportText.Number(n)} {(n == 1 ? one : many ?? one + "s")}";
}
