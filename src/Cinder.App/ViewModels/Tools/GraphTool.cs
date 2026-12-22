using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Platform.Storage;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// GRAPH — communication graph builder.
// =====================================================================================

public sealed partial class GraphTool
{
    /// <summary>Hard stop for one ingest, so a huge mail store cannot grow the graph without bound.</summary>
    private const int MaxInteractionsPerIngest = 25_000;

    public CommunicationGraph Graph { get; } = new();
    public ObservableCollection<GraphNode> Nodes { get; } = new();
    public ObservableCollection<GraphEdgeRow> Edges { get; } = new();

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
        // No timestamp: a hand-entered link has no event time, and "now" would look like one.
        Graph.AddInteraction(From.Trim(), To.Trim(), string.IsNullOrWhiteSpace(Source) ? "manual" : Source.Trim(), null, Subject);
        Refresh();
        From = ""; To = ""; Subject = "";
        StatusLine = "Link added.";
    }

    [RelayCommand]
    private void ClearGraph()
    {
        Graph.Clear();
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

        StatusLine = "Reading mail…";
        var progress = new Progress<(int Files, int Links)>(p =>
            StatusLine = $"Reading mail… {p.Files:N0} files, {p.Links:N0} sender-recipient links");
        var result = new IngestResult();
        try
        {
            await Task.Run(() => ScanFolderForEmail(root, Graph, result, progress, ct), ct);
            StatusLine = result.Links == 0
                ? $"No readable .eml, .msg or .mbox mail found under {root}."
                : $"Added {result.Links:N0} links from {result.Files:N0} files under {root}."
                  + (result.Unreadable > 0 ? $" {result.Unreadable:N0} files could not be read." : "")
                  + (result.Capped ? $" Stopped at the {MaxInteractionsPerIngest:N0}-link limit; ingest subfolders separately for the rest." : "");
        }
        catch (OperationCanceledException)
        {
            StatusLine = $"Stopped. {result.Links:N0} links read before stopping were kept.";
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not read {root}: {ex.Message}";
        }
        Refresh();
    }

    private sealed class IngestResult
    {
        public int Files;
        public int Links;
        public int Unreadable;
        public bool Capped;
    }

    private static void ScanFolderForEmail(
        string root, CommunicationGraph graph, IngestResult result, IProgress<(int, int)> progress, CancellationToken ct)
    {
        foreach (var path in Directory.EnumerateFiles(root, "*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
        }))
        {
            ct.ThrowIfCancellationRequested();
            if (result.Links >= MaxInteractionsPerIngest)
            {
                result.Capped = true;
                return;
            }
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".msg" or ".eml" or ".mbox")) continue;
            result.Files++;
            try
            {
                switch (ext)
                {
                    case ".msg":
                        IngestMsg(path, graph, ref result.Links);
                        break;
                    case ".eml":
                        IngestEml(path, graph, ref result.Links);
                        break;
                    default:
                        IngestMbox(path, graph, ref result.Links, ct);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                result.Unreadable++;
            }
            progress.Report((result.Files, result.Links));
        }
    }

    private static void IngestMsg(string path, CommunicationGraph graph, ref int added)
    {
        using var msg = new MsgReader.Outlook.Storage.Message(path);
        var from = msg.GetEmailSender(false, false) ?? "";
        var to = msg.GetEmailRecipients(MsgReader.Outlook.RecipientType.To, false, false) ?? "";
        var cc = msg.GetEmailRecipients(MsgReader.Outlook.RecipientType.Cc, false, false) ?? "";
        AddFromHeader(graph, from, JoinRecipients(to, cc), "msg", ToUtc(msg.SentOn), msg.Subject ?? "", ref added);
    }

    private static void IngestEml(string path, CommunicationGraph graph, ref int added)
    {
        using var fs = File.OpenRead(path);
        var msg = MsgReader.Mime.Message.Load(fs);
        var from = msg.Headers.From?.Address ?? "";
        var recipients = (msg.Headers.To ?? []).Concat(msg.Headers.Cc ?? []).Select(t => t.Address);
        // DateSent is DateTime.MinValue when the header is absent or unparseable.
        AddFromHeader(graph, from, string.Join(", ", recipients), "eml", ToUtc(msg.Headers.DateSent), msg.Headers.Subject ?? "", ref added);
    }

    private static string JoinRecipients(string to, string cc) =>
        string.IsNullOrWhiteSpace(cc) ? to : string.IsNullOrWhiteSpace(to) ? cc : to + ", " + cc;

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

    private static void IngestMbox(string path, CommunicationGraph graph, ref int added, CancellationToken ct)
    {
        // One header reader for the Email tool, the timeline and this graph: it handles folded
        // lines, repeated headers and body lines that begin "From ".
        using var sr = new StreamReader(path);
        foreach (var headers in MboxHeaderReader.ReadMessages(sr, ct))
        {
            if (added >= MaxInteractionsPerIngest) break;
            var from = MboxHeaderReader.Get(headers, "From");
            var to = JoinRecipients(MboxHeaderReader.Get(headers, "To"), MboxHeaderReader.Get(headers, "Cc"));
            var date = MboxHeaderReader.Get(headers, "Date");
            DateTimeOffset? ts = !string.IsNullOrWhiteSpace(date)
                && DateTimeOffset.TryParse(StripTrailingComment(date), CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out var parsed)
                ? parsed.ToUniversalTime()
                : null;
            AddFromHeader(graph, from, to, "mbox", ts, MboxHeaderReader.Get(headers, "Subject"), ref added);
        }
    }

    /// <summary>"… +0000 (UTC)" is a valid RFC 5322 date that .NET will not parse with the comment attached.</summary>
    private static string StripTrailingComment(string date)
    {
        var open = date.LastIndexOf('(');
        return open > 0 && date.TrimEnd().EndsWith(')') ? date[..open].TrimEnd() : date;
    }

    private static void AddFromHeader(CommunicationGraph graph, string from, string to,
                                       string source, DateTimeOffset? ts, string subject, ref int added)
    {
        if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)) return;
        var sender = ExtractAddress(from);
        // One link per recipient.
        foreach (var recipient in to.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var address = ExtractAddress(recipient);
            if (address.Length == 0) continue;
            graph.AddInteraction(sender, address, source, ts, subject);
            added++;
        }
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
        Nodes.Clear();
        // Most-connected first: that is the question the examiner is asking of this list.
        foreach (var n in Graph.Nodes.OrderByDescending(n => n.InCount + n.OutCount).ThenBy(n => n.Identity, StringComparer.OrdinalIgnoreCase))
        {
            Nodes.Add(n);
        }
        SelectedNode = keep is null ? null : Nodes.FirstOrDefault(n => string.Equals(n.Identity, keep, StringComparison.OrdinalIgnoreCase));
        RefreshEdges();
    }

    private void RefreshEdges()
    {
        Edges.Clear();
        var who = SelectedNode?.Identity;
        foreach (var e in Graph.Edges)
        {
            if (who is not null
                && !string.Equals(e.From, who, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(e.To, who, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            Edges.Add(new GraphEdgeRow(e.From, e.To, e.Source,
                e.Timestamp?.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "",
                e.Subject ?? ""));
        }
    }

    [RelayCommand]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        var rows = Edges.Select(e => (object)new { e.From, e.To, SentUtc = e.SentUtc, e.Source, e.Subject }).ToList();
        if (await ToolExport.SaveRowsAsync(Id, "communications", format, rows, ct) is { } status) StatusLine = status;
    }
}

/// <summary>One sender-to-recipient link as shown in the message list. <see cref="SentUtc"/> is blank when the message carries no date.</summary>
public sealed record GraphEdgeRow(string From, string To, string Source, string SentUtc, string Subject);
