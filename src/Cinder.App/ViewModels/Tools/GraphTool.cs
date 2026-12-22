using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Evidence;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// GRAPH: who wrote to whom, from mail or added by hand.
// =====================================================================================

public sealed partial class GraphTool
{
    /// <summary>Hard stop for one ingest, so a huge mail store cannot grow the graph without bound.</summary>
    internal const int MaxInteractionsPerIngest = 25_000;

    private readonly BulkCollection<GraphNode> _nodes = new();
    private readonly BulkCollection<GraphEdgeRow> _edges = new();

    /// <summary>The messages already in the graph, so adding the same mail again cannot count one twice.</summary>
    private readonly HashSet<string> _messages = new(StringComparer.Ordinal);

    /// <summary>Counts the times the list was cleared, so a read that began before does not fill the new one.</summary>
    private int _generation;

    /// <summary>The folders added so far: the evidence named on exports.</summary>
    private readonly List<string> _folders = [];

    public CommunicationGraph Graph { get; } = new();
    public ObservableCollection<GraphNode> Nodes => _nodes;
    public ObservableCollection<GraphEdgeRow> Edges => _edges;

    [ObservableProperty] private string _from = "";
    [ObservableProperty] private string _to = "";
    [ObservableProperty] private string _source = "manual";
    [ObservableProperty] private string? _subject;
    [ObservableProperty] private string? _statusLine;

    /// <summary>The person picked in the left list; the message list narrows to them.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EdgesHeading), nameof(HasSelectedNode))]
    private GraphNode? _selectedNode;

    public bool HasSelectedNode => SelectedNode is not null;

    public string EdgesHeading => SelectedNode is { } n ? $"MESSAGES TO OR FROM {n.Identity.ToUpperInvariant()}" : "ALL MESSAGES";

    partial void OnSelectedNodeChanged(GraphNode? value) => RefreshEdges();

    [RelayCommand]
    private void ShowAll() => SelectedNode = null;

    [RelayCommand]
    private void AddEdge()
    {
        if (string.IsNullOrWhiteSpace(From) || string.IsNullOrWhiteSpace(To))
        {
            StatusLine = "Not added: fill in both who sent it and who received it.";
            return;
        }
        if (RefuseToMixCases() is { } refused)
        {
            StatusLine = refused;
            return;
        }
        // No timestamp: a hand-entered link has no event time, and "now" would look like one.
        Graph.AddInteraction(From.Trim(), To.Trim(), string.IsNullOrWhiteSpace(Source) ? "manual" : Source.Trim(), null, Subject);
        TieResultsTo(ActiveCaseContext.Current);
        Refresh();
        From = ""; To = ""; Subject = "";
        StatusLine = "Link added.";
    }

    [RelayCommand]
    private void ClearGraph()
    {
        Graph.Clear();
        _messages.Clear();
        _generation++;
        _folders.Clear();
        SetCoverage(null);
        ReleaseResults();
        Refresh();
        StatusLine = "Graph cleared.";
    }

    /// <summary>
    /// Walk a folder of email files (.eml / .msg / .mbox) and build the graph from the
    /// From / To / Cc headers. Pure C# via MsgReader and an in-house MBOX header scanner.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task IngestEmailFolderAsync(CancellationToken ct)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Pick a folder containing .eml / .msg / .mbox files",
        });
        var root = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(root)) return;

        await IngestPathAsync(root, ct);
    }

    /// <summary>
    /// Reads the mail under <paramref name="root"/> into the graph, as the command does after the
    /// folder picker. The mail is read into a list of its own on the thread pool and joins the
    /// graph on screen only when it is complete, so stopping leaves the graph as it was.
    /// </summary>
    internal async Task IngestPathAsync(string root, CancellationToken ct, int maxLinks = MaxInteractionsPerIngest)
    {
        if (RefuseToMixCases() is { } refused)
        {
            StatusLine = refused;
            return;
        }
        // The run belongs to the case it started under, even if the examiner switches case before it ends.
        var custodyCase = ActiveCaseContext.Current;
        StatusLine = "Reading mail…";
        var running = true;
        var generation = _generation;
        var progress = new Progress<(int Files, int Links)>(p =>
        {
            if (running)
            {
                StatusLine = $"Reading mail… {p.Files:N0} files, {p.Links:N0} sender-recipient links";
            }
        });
        var scan = new MailScan(_messages.ToHashSet(StringComparer.Ordinal), maxLinks);
        try
        {
            await Task.Run(() => ScanFolderForEmail(root, scan, progress, ct), ct);
            ct.ThrowIfCancellationRequested();
            running = false;
            if (generation != _generation)
            {
                StatusLine = "Nothing added: the list was cleared while the folder was being read.";
                await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "superseded", rows: 0);
                return;
            }
            if (custodyCase is null ? ActiveCaseContext.Current is not null : !custodyCase.IsSameCase(ActiveCaseContext.Current))
            {
                StatusLine = "Nothing added: another case was opened while the mail was being read. Add the folder again in the case it belongs to.";
                await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "superseded", rows: 0);
                return;
            }
            foreach (var link in scan.Links)
            {
                Graph.AddInteraction(link.From, link.To, link.Source, link.SentUtc, link.Subject);
            }
            _messages.UnionWith(scan.Read);
            _folders.Add(root);
            TieResultsTo(custodyCase);
            var coverage = new ScanCompleteness();
            coverage.Merge(Coverage);
            coverage.Merge(scan.Completeness);
            SetCoverage(coverage);
            Refresh();
            StatusLine = scan.Describe(root);
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "completed", rows: scan.Links.Count,
                truncated: !scan.Completeness.IsComplete,
                detail: new { scan.Files, AlreadyInGraph = scan.Known, WithoutSenderOrRecipient = scan.Incomplete }, coverage: scan.Completeness);
        }
        catch (OperationCanceledException)
        {
            running = false;
            StatusLine = "Stopped. Nothing from this folder was added.";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "stopped", rows: 0);
        }
        catch (Exception ex)
        {
            running = false;
            StatusLine = $"Could not read {root}: {ex.Message}";
            await ActiveCaseContext.LogRunAsync(custodyCase, Id, root, "failed", rows: 0, reason: ex.Message);
        }
    }

    private sealed record Link(string From, string To, string Source, DateTimeOffset? SentUtc, string Subject);

    /// <summary>What one folder gave. <paramref name="known"/> holds the messages already in the graph.</summary>
    private sealed class MailScan(HashSet<string> known, int maxLinks)
    {
        public List<Link> Links { get; } = [];
        public List<string> Read { get; } = [];
        public ScanCompleteness Completeness { get; } = new();
        public int Files { get; set; }
        public int Known { get; private set; }
        public int Incomplete { get; private set; }

        /// <summary>True when the limit was reached with mail still to read.</summary>
        public bool Capped { get; private set; }

        /// <summary>
        /// Adds one message, one link per recipient. <paramref name="id"/> is the file and the
        /// message's place in it. Returns false when there is no room left, without adding any
        /// part of the message, so a later run can pick it up whole.
        /// </summary>
        public bool Add(string id, string from, IReadOnlyList<string> to, string source, DateTimeOffset? sent, string subject)
        {
            if (known.Contains(id))
            {
                Known++;
                return true;
            }
            var recipients = to.Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (string.IsNullOrWhiteSpace(from) || recipients.Count == 0)
            {
                Incomplete++;
                Read.Add(id);
                return true;
            }
            if (Links.Count > 0 && Links.Count + recipients.Count > maxLinks)
            {
                Capped = true;
                return false;
            }
            Links.AddRange(recipients.Select(r => new Link(from, r, source, sent, subject)));
            Read.Add(id);
            return true;
        }

        public string Describe(string root)
        {
            var text = Links.Count == 0
                ? Files == 0 ? $"No .eml, .msg or .mbox mail was found under {root}." : $"Nothing new to add from the {Files:N0} mail files under {root}."
                : $"Added {Links.Count:N0} links from {Files:N0} files under {root}.";
            if (Known > 0)
            {
                text += $" {Known:N0} message{(Known == 1 ? " was" : "s were")} already in the graph and not counted again.";
            }
            if (Incomplete > 0)
            {
                text += $" {Incomplete:N0} message{(Incomplete == 1 ? " names" : "s name")} no sender or no recipient and cannot be shown.";
            }
            return text;
        }
    }

    private static void ScanFolderForEmail(string root, MailScan scan, IProgress<(int, int)> progress, CancellationToken ct)
    {
        foreach (var path in EvidenceFolder.Files(root, scan.Completeness, ct))
        {
            ct.ThrowIfCancellationRequested();
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".msg" or ".eml" or ".mbox")) continue;
            scan.Files++;
            try
            {
                switch (ext)
                {
                    case ".msg":
                        IngestMsg(path, scan);
                        break;
                    case ".eml":
                        IngestEml(path, scan);
                        break;
                    default:
                        IngestMbox(path, scan, ct);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                scan.Completeness.Add(ScanGapKind.UnreadFile, path, ex.Message);
            }
            if (scan.Capped)
            {
                scan.Completeness.Add(ScanGapKind.LimitReached, root,
                    $"stopped at {scan.Links.Count:N0} links with mail still unread. Add the same folder again to continue from there");
                return;
            }
            progress.Report((scan.Files, scan.Links.Count));
        }
    }

    private static void IngestMsg(string path, MailScan scan)
    {
        using var msg = new MsgReader.Outlook.Storage.Message(path);
        // The structured lists, not the joined display text: a name such as "Example, Alice"
        // has a comma in it and would be taken for two people.
        var recipients = (msg.Recipients ?? [])
            .Where(r => r.Type is MsgReader.Outlook.RecipientType.To or MsgReader.Outlook.RecipientType.Cc)
            .Select(r => Address(r.Email, r.DisplayName)).ToList();
        scan.Add(path, Address(msg.Sender?.Email, msg.Sender?.DisplayName), recipients, "msg", ToUtc(msg.SentOn), msg.Subject ?? "");
    }

    private static void IngestEml(string path, MailScan scan)
    {
        using var fs = File.OpenRead(path);
        var msg = MsgReader.Mime.Message.Load(fs);
        var recipients = (msg.Headers.To ?? []).Concat(msg.Headers.Cc ?? []).Select(t => Address(t.Address, t.DisplayName)).ToList();
        // DateSent is DateTime.MinValue when the header is absent or unparseable.
        scan.Add(path, Address(msg.Headers.From?.Address, msg.Headers.From?.DisplayName), recipients,
            "eml", ToUtc(msg.Headers.DateSent), msg.Headers.Subject ?? "");
    }

    /// <summary>The address, or the name when the message gives no usable address.</summary>
    private static string Address(string? address, string? name) =>
        string.IsNullOrWhiteSpace(address) ? (name ?? "").Trim() : ExtractAddress(address);

    /// <summary>
    /// A sent time as UTC, or null when the message does not carry one. Never "now": an
    /// invented time in an evidence column is worse than a blank.
    /// </summary>
    private static DateTimeOffset? ToUtc(object? value) => value switch
    {
        DateTimeOffset dto when dto != default => dto.ToUniversalTime(),
        DateTime dt when dt != default => dt.Kind == DateTimeKind.Local
            ? new DateTimeOffset(dt).ToUniversalTime()
            : new DateTimeOffset(DateTime.SpecifyKind(dt, DateTimeKind.Utc), TimeSpan.Zero),
        _ => null,
    };

    private static void IngestMbox(string path, MailScan scan, CancellationToken ct)
    {
        // One header reader and one date reader for the Email tool, the timeline and this graph:
        // folded lines, repeated headers, body lines that begin "From ", and "(UTC)" after a date.
        using var sr = new StreamReader(path);
        var n = 0;
        foreach (var headers in MboxHeaderReader.ReadMessages(sr, ct))
        {
            var to = SplitAddresses(MboxHeaderReader.Get(headers, "To")).Concat(SplitAddresses(MboxHeaderReader.Get(headers, "Cc")))
                .Select(ExtractAddress).ToList();
            var added = scan.Add($"{path}#{++n}", ExtractAddress(MboxHeaderReader.Get(headers, "From")), to, "mbox",
                TimelineIngester.ParseMailDate(MboxHeaderReader.Get(headers, "Date"))?.ToUniversalTime(),
                MboxHeaderReader.Get(headers, "Subject"));
            if (!added)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Splits a To or Cc header into its addresses. A comma inside a quoted name
    /// (<c>"Example, Alice" &lt;alice@example.com&gt;</c>) or a comment does not separate two
    /// people, comments are dropped, and a group's name (<c>Team: a@x, b@x;</c>) is not one of
    /// its members.
    /// </summary>
    internal static IReadOnlyList<string> SplitAddresses(string header)
    {
        var parts = new List<string>();
        var part = new System.Text.StringBuilder();
        var (quoted, comment, literal) = (false, 0, false);
        for (var i = 0; i < header.Length; i++)
        {
            var c = header[i];
            if (c == '\\' && (quoted || comment > 0) && i + 1 < header.Length)
            {
                i++;
                if (comment == 0)
                {
                    part.Append(c).Append(header[i]);
                }
            }
            else if (quoted)
            {
                quoted = c != '"';
                part.Append(c);
            }
            else if (c == '(')
            {
                comment++;
            }
            else if (comment > 0)
            {
                comment -= c == ')' ? 1 : 0;
            }
            else if (c == ':' && !literal)
            {
                part.Clear();   // what came before it was the name of a group
            }
            else if (c is ',' or ';')
            {
                parts.Add(part.ToString());
                part.Clear();
            }
            else
            {
                quoted = c == '"';
                literal = c == '[' || (literal && c != ']');
                part.Append(c);
            }
        }
        if (quoted || comment > 0)
        {
            // A quote or bracket that never closes: better to split at every comma than to lose everyone after it.
            return header.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        parts.Add(part.ToString());
        return [.. parts.Select(p => p.Trim()).Where(p => p.Length > 0)];
    }

    internal static string ExtractAddress(string headerValue)
    {
        // Headers come in two shapes: "Name <foo@bar>" and "foo@bar". Pull just the address.
        var s = headerValue.Trim();
        var lt = s.LastIndexOf('<');
        var gt = s.LastIndexOf('>');
        if (lt >= 0 && gt > lt)
        {
            return s[(lt + 1)..gt].Trim();
        }
        return s.Trim('"', ' ');
    }

    private void Refresh()
    {
        var keep = SelectedNode?.Identity;
        // Most-connected first: that is the question the examiner is asking of this list.
        _nodes.ReplaceAll(Graph.Nodes.OrderByDescending(n => n.InCount + n.OutCount).ThenBy(n => n.Identity, StringComparer.OrdinalIgnoreCase));
        SelectedNode = keep is null ? null : Nodes.FirstOrDefault(n => string.Equals(n.Identity, keep, StringComparison.OrdinalIgnoreCase));
        RefreshEdges();
    }

    private void RefreshEdges()
    {
        var rows = new List<GraphEdgeRow>();
        var who = SelectedNode?.Identity;
        foreach (var e in Graph.Edges)
        {
            if (who is not null
                && !string.Equals(e.From, who, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(e.To, who, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            rows.Add(new GraphEdgeRow(e.From, e.To, e.Source,
                e.Timestamp?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "",
                e.Subject ?? ""));
        }
        _edges.ReplaceAll(rows);
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Edges.Select(e => (object)new { e.From, e.To, SentUtc = e.SentUtc, e.Source, e.Subject }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "communications", format, rows, ct, ExportSource(), ExportCase) is { } status) StatusLine = status;
    }

    internal ToolExport.Source ExportSource() => new(
        Title, _folders.Count == 0 ? null : string.Join("; ", _folders), CoverageNotice, Coverage,
        SelectedNode is { } person ? new { OnlyMessagesOf = person.Identity } : null);
}

/// <summary>One sender-to-recipient link as shown in the message list. <see cref="SentUtc"/> is blank when the message carries no date.</summary>
public sealed record GraphEdgeRow(string From, string To, string Source, string SentUtc, string Subject);
