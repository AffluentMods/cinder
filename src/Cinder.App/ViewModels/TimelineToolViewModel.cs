using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Custody;
using Cinder.Core.Evidence;
using Cinder.Search;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels;

/// <summary>
/// The super-timeline: every timestamped event read from one or more evidence folders, in time
/// order, with date, user, source, text and ATT&amp;CK filters.
///
/// <para>Three rules keep what is on screen and what is written to disk honest:</para>
/// <list type="bullet">
/// <item>Each open case has its own timeline, with its own filters. Switching case switches the
/// timeline, so one case's events are never shown, bookmarked or exported under another.</item>
/// <item>An ingest never changes the timeline the grid is reading. It builds a new one on the
/// thread pool (the existing events plus the new folder's) and the finished timeline replaces
/// the old one on the UI thread. While it runs, Refresh and Export are disabled.</item>
/// <item>Filters take effect when applied (Refresh, or Enter in a filter box). Export writes the
/// events matching the filter that was last applied, which is the filter the grid is showing,
/// not whatever has been typed since.</item>
/// </list>
/// </summary>
public sealed partial class TimelineToolViewModel : ViewModelBase
{
    /// <summary>Events shown in the grid. The status line says so when more match.</summary>
    internal const int MaxShown = 5_000;

    private const int HistogramBuckets = 64;
    private const int HistogramHeight = 44;

    /// <summary>One case's timeline, or the one built while no case was open.</summary>
    private sealed class CaseTimeline(CaseSession? session)
    {
        public CaseSession? Case { get; } = session;
        public SuperTimeline Timeline { get; set; } = new();
        public ScanCompleteness Coverage { get; set; } = new();
        public List<string> Folders { get; } = [];
        public int WithoutTime { get; set; }
        public DateTimeOffset From { get; set; } = DateTimeOffset.UtcNow.AddYears(-1);
        public DateTimeOffset To { get; set; } = DateTimeOffset.UtcNow;
        public (string? User, string? Text, string? Source, string? Mitre) Filters { get; set; }

        /// <summary>The folders read, as the evidence named on bookmarks, exports and custody entries.</summary>
        public string? Evidence => Folders.Count == 0 ? null : string.Join("; ", Folders);
    }

    private readonly List<CaseTimeline> _timelines = [];
    private CaseTimeline _current;

    /// <summary>The current timeline. Replaced, never modified in place, once events are in it.</summary>
    public SuperTimeline Timeline => _current.Timeline;

    /// <summary>What the folders read so far could not give the timeline, or null when nothing was passed over.</summary>
    [ObservableProperty]
    private string? _coverageNotice;

    public ObservableCollection<TimelineEvent> Events { get; } = new();
    public ObservableCollection<int> Histogram { get; } = new();

    [ObservableProperty]
    private DateTimeOffset _from = DateTimeOffset.UtcNow.AddYears(-1);

    [ObservableProperty]
    private DateTimeOffset _to = DateTimeOffset.UtcNow;

    [ObservableProperty]
    private string? _userFilter;

    [ObservableProperty]
    private string? _textFilter;

    /// <summary>One or more source names or parts of names, separated by commas: <c>evtx, browser</c>.</summary>
    [ObservableProperty]
    private string? _sourceFilter;

    /// <summary>
    /// ATT&amp;CK technique or tactic id prefix (<c>T1078</c>, <c>T1053</c>, <c>TA0002</c>).
    /// Matches by prefix so <c>T1053</c> catches <c>T1053.005</c>.
    /// </summary>
    [ObservableProperty]
    private string? _mitreFilter;

    [ObservableProperty]
    private string _statusLine = "No events yet.";

    [ObservableProperty]
    private TimelineEvent? _selectedEvent;

    [ObservableProperty]
    private string? _bookmarkNote;

    /// <summary>True while a folder is being read. Refresh and Export wait for it.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand), nameof(ExportCommand), nameof(ClearCommand))]
    [NotifyPropertyChangedFor(nameof(ShowEmptyState), nameof(ShowNoMatches))]
    private bool _isIngesting;

    /// <summary>True when a filter box or date has been changed since the grid was last refreshed.</summary>
    [ObservableProperty]
    private bool _filtersEdited;

    /// <summary>The filter the grid is showing. Export uses this, not the boxes.</summary>
    private AppliedFilter _applied;

    public TimelineToolViewModel()
    {
        _current = TimelineOf(ActiveCaseContext.Current);
        ActiveCaseContext.Changed += ShowTimelineOf;
        _applied = Snapshot();
        Events.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(ShowEmptyState));
            OnPropertyChanged(nameof(ShowNoMatches));
        };
    }

    /// <summary>The timeline kept for <paramref name="session"/> (null for work done with no case open), made when there is none yet.</summary>
    private CaseTimeline TimelineOf(CaseSession? session)
    {
        var found = _timelines.Find(t => session is null ? t.Case is null : session.IsSameCase(t.Case));
        if (found is null)
        {
            _timelines.Add(found = new CaseTimeline(session));
        }
        return found;
    }

    /// <summary>Puts away the timeline on screen, with its filters, and shows the one that belongs to the case now open.</summary>
    private void ShowTimelineOf(CaseSession? session)
    {
        var next = TimelineOf(session);
        if (ReferenceEquals(next, _current))
        {
            return;
        }
        var previous = _current;
        previous.From = From;
        previous.To = To;
        previous.Filters = (UserFilter, TextFilter, SourceFilter, MitreFilter);

        _current = next;
        From = next.From;
        To = next.To;
        (UserFilter, TextFilter, SourceFilter, MitreFilter) = next.Filters;
        SelectedEvent = null;
        BookmarkNote = null;
        OnPropertyChanged(nameof(Timeline));
        ShowCurrent();
        if (next.Timeline.Count == 0 && previous.Timeline.Count > 0)
        {
            StatusLine = "No events yet. Each case has its own timeline; the one you were looking at " +
                         (previous.Case is null ? "was built with no case open and returns when none is." : $"belongs to \"{previous.Case.Name}\".");
        }
    }

    /// <summary>Lets go of a closed case's timeline. The evidence is untouched and can be read again.</summary>
    internal void Forget(CaseSession session) => _timelines.RemoveAll(t => session.IsSameCase(t.Case) && !ReferenceEquals(t, _current));

    private void UpdateCoverageNotice()
    {
        var gaps = _current.Coverage.IsComplete ? null : _current.Coverage.Describe();
        var undated = _current.WithoutTime == 0 ? null
            : $"{_current.WithoutTime:N0} record{(_current.WithoutTime == 1 ? " has" : "s have")} no usable time and {(_current.WithoutTime == 1 ? "is" : "are")} not on the timeline.";
        var notice = string.Join(" ", new[] { gaps, undated }.Where(s => s is not null));
        CoverageNotice = notice.Length == 0 ? null : "This timeline does not hold everything in the folders read. " + notice;
    }

    /// <summary>True when at least one event has been ingested.</summary>
    public bool HasEvents => Timeline.Count > 0;

    /// <summary>Nothing ingested yet: the view offers "Ingest folder…".</summary>
    public bool ShowEmptyState => !HasEvents && !IsIngesting;

    /// <summary>Events exist but the applied filter matches none: the view says that, not "no events yet".</summary>
    public bool ShowNoMatches => HasEvents && Events.Count == 0 && !IsIngesting;

    partial void OnFromChanged(DateTimeOffset value) => FiltersEdited = true;
    partial void OnToChanged(DateTimeOffset value) => FiltersEdited = true;
    partial void OnUserFilterChanged(string? value) => FiltersEdited = true;
    partial void OnTextFilterChanged(string? value) => FiltersEdited = true;
    partial void OnSourceFilterChanged(string? value) => FiltersEdited = true;
    partial void OnMitreFilterChanged(string? value) => FiltersEdited = true;

    /// <summary>Flags the selected event as a finding in the open case; Reports turns it into an exhibit.</summary>
    [RelayCommand]
    private async Task BookmarkSelectedAsync(CancellationToken ct)
    {
        // Log to the case this work started under, even if the examiner switches case before it ends.
        var custodyCase = Cinder.App.Services.ActiveCaseContext.Current;
        var e = SelectedEvent;
        var session = ActiveCaseContext.Current;
        if (e is null)
        {
            StatusLine = "Select an event to bookmark.";
            return;
        }
        if (session?.Path is null)
        {
            StatusLine = "Open a case first — bookmarks live in the case file.";
            return;
        }
        if (!session.IsSameCase(_current.Case))
        {
            StatusLine = "Not bookmarked: this timeline does not belong to the open case.";
            return;
        }
        try
        {
            var values = new Dictionary<string, string?>
            {
                ["Timestamp"] = e.Timestamp.ToString("O"),
                ["Source"] = e.Source,
                ["User"] = e.User,
                ["ATT&CK"] = e.TagsDisplay,
                ["Summary"] = e.Summary,
            };
            var title = $"Timeline: {e.Timestamp:u} {e.Source} — {(e.Summary.Length > 60 ? e.Summary[..60] + "…" : e.Summary)}";
            var store = new Cinder.Core.Cases.BookmarkStore(new Cinder.Core.Cases.CaseStore(session.Path));
            var bm = await store.AddAsync(session.Id, Environment.UserName, "timeline", _current.Evidence, title, BookmarkNote,
                System.Text.Json.JsonSerializer.Serialize(values), ct);
            await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.Annotation, new
            {
                Kind = "bookmark",
                BookmarkId = bm.Id,
                Tool = "timeline",
                Evidence = _current.Evidence,
                Title = title,
                Note = BookmarkNote,
                RowSha256 = Cinder.Core.Cases.BookmarkStore.RowSha256(bm.RowJson),
            }, CancellationToken.None);
            StatusLine = $"Bookmarked #{bm.Id}: {title}";
            BookmarkNote = null;
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not add the bookmark: {ex.Message}";
        }
    }

    /// <summary>Ids the tagger can emit, for the filter's suggestion list.</summary>
    public IReadOnlyList<string> KnownMitreIds { get; } =
        MitreTagger.KnownIds.OrderBy(id => id, StringComparer.Ordinal).Select(MitreTagger.Describe).ToArray();

    /// <summary>
    /// A filter as applied: the date window, the library filter (user, text, technique) and the
    /// source terms, which are matched here because a source is named like
    /// <c>evtx.Security</c> and an examiner types <c>evtx</c>.
    /// </summary>
    internal readonly record struct AppliedFilter(
        DateTimeOffset From, DateTimeOffset To, TimelineFilter Filter, IReadOnlyList<string> SourceTerms)
    {
        public bool Matches(TimelineEvent e) => SourceMatches(e.Source, SourceTerms);
    }

    private AppliedFilter Snapshot() => new(
        From,
        InclusiveEnd(To),
        new TimelineFilter(
            User: string.IsNullOrWhiteSpace(UserFilter) ? null : UserFilter.Trim(),
            TextContains: string.IsNullOrWhiteSpace(TextFilter) ? null : TextFilter.Trim(),
            MitreTechnique: NormaliseMitre(MitreFilter)),
        ParseSourceTerms(SourceFilter));

    /// <summary>
    /// A "to" date picked in the calendar is midnight at the start of that day. The examiner
    /// means the whole day, so the window runs to its last instant.
    /// </summary>
    internal static DateTimeOffset InclusiveEnd(DateTimeOffset to) =>
        to.TimeOfDay == TimeSpan.Zero && to < DateTimeOffset.MaxValue.AddDays(-1) ? to.AddDays(1).AddTicks(-1) : to;

    /// <summary>Splits "evtx, browser.history" into its terms. Empty input means "any source".</summary>
    internal static IReadOnlyList<string> ParseSourceTerms(string? raw) =>
        string.IsNullOrWhiteSpace(raw)
            ? []
            : raw.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>True when there are no terms, or the source contains any of them, ignoring case.</summary>
    internal static bool SourceMatches(string source, IReadOnlyList<string> terms)
    {
        if (terms.Count == 0)
        {
            return true;
        }
        foreach (var term in terms)
        {
            if (source.Contains(term, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Accepts "T1078", "T1078 Valid Accounts" (from the picker), or whitespace.</summary>
    private static string? NormaliseMitre(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }
        var first = raw.Trim().Split(' ', 2)[0];
        return first.Length == 0 ? null : first;
    }

    /// <summary>Every event matching <paramref name="filter"/>, in time order.</summary>
    private static IEnumerable<TimelineEvent> Matching(SuperTimeline timeline, AppliedFilter filter)
    {
        foreach (var e in timeline.Range(filter.From, filter.To, filter.Filter))
        {
            if (filter.Matches(e))
            {
                yield return e;
            }
        }
    }

    /// <summary>What Export writes: everything matching the filter the grid is showing.</summary>
    internal List<TimelineEvent> EventsForExport() => [.. Matching(Timeline, _applied)];

    private bool CanUseTimeline() => !IsIngesting;

    /// <summary>Applies the filter boxes: the grid, the histogram and later exports all use this snapshot.</summary>
    [RelayCommand(CanExecute = nameof(CanUseTimeline))]
    private void Refresh() => ShowCurrent();

    private void ShowCurrent()
    {
        _applied = Snapshot();
        FiltersEdited = false;
        Events.Clear();
        Histogram.Clear();

        var applied = _applied;
        var counts = new int[HistogramBuckets];
        var span = (applied.To - applied.From).Ticks;
        var matched = 0;
        foreach (var e in Matching(Timeline, applied))
        {
            if (matched < MaxShown)
            {
                Events.Add(e);
            }
            matched++;
            if (span > 0)
            {
                var bucket = (int)((e.Timestamp - applied.From).Ticks * (double)HistogramBuckets / span);
                counts[Math.Clamp(bucket, 0, HistogramBuckets - 1)]++;
            }
        }
        // Bar heights are scaled to the strip; raw counts would overflow it.
        var peak = counts.Max();
        foreach (var c in counts)
        {
            Histogram.Add(peak == 0 ? 0 : c == 0 ? 0 : Math.Max(2, c * HistogramHeight / peak));
        }

        StatusLine = DescribeShown(Events.Count, matched, Timeline.Count);
        UpdateCoverageNotice();
        OnPropertyChanged(nameof(HasEvents));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(ShowNoMatches));
    }

    /// <summary>The status line under the histogram. Says plainly when the grid is a prefix of what matched.</summary>
    internal static string DescribeShown(int shown, int matched, int total)
    {
        if (total == 0)
        {
            return "No events yet.";
        }
        if (matched == 0)
        {
            return $"No events match the dates and filters. The timeline holds {total:N0} events.";
        }
        return matched > shown
            ? $"Showing the first {shown:N0} of {matched:N0} matching events, earliest first. Narrow the dates or filters to see the rest. Export writes all {matched:N0}."
            : matched == total
                ? $"Showing all {total:N0} events."
                : $"Showing {matched:N0} of {total:N0} events.";
    }

    /// <summary>
    /// Writes every event matching the applied filter — not only the rows the grid shows — as
    /// Timesketch JSONL, Timesketch CSV, or the Sleuth Kit body format.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanUseTimeline))]
    private async Task ExportAsync(string format, CancellationToken ct)
    {
        // Everything the export needs is taken now: the examiner can switch case while the save
        // dialog is open, and the file has to hold, and be logged to, the case they exported from.
        var source = _current;
        var applied = _applied;
        var unapplied = FiltersEdited;
        var notice = CoverageNotice;
        var (ext, label) = format switch
        {
            "jsonl" => ("jsonl", "Timesketch JSONL"),
            "body" => ("body", "bodyfile (mactime)"),
            _ => ("csv", "Timesketch CSV"),
        };

        var path = await ToolDialog.SaveFileAsync($"Export timeline as {label}", $"timeline.{ext}", ext);
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        ct.ThrowIfCancellationRequested();
        await ExportToAsync(path, format, label, source, applied, unapplied, notice);
    }

    /// <summary>Exports the timeline on screen to <paramref name="path"/>, as the command does after the save dialog.</summary>
    internal Task ExportToAsync(string path, string format) =>
        ExportToAsync(path, format, format, _current, _applied, FiltersEdited, CoverageNotice);

    private async Task ExportToAsync(
        string path, string format, string label, CaseTimeline source, AppliedFilter applied, bool unapplied, string? notice)
    {
        StatusLine = $"Exporting {label}…";
        try
        {
            var events = Matching(source.Timeline, applied).ToList();
            var written = await Task.Run(() =>
            {
                using var w = new StreamWriter(path, append: false, System.Text.Encoding.UTF8);
                return format switch
                {
                    "jsonl" => TimelineExporter.WriteTimesketchJsonl(events, w),
                    "body" => TimelineExporter.WriteBodyfile(events, w),
                    _ => TimelineExporter.WriteTimesketchCsv(events, w),
                };
            });
            var notes = await ToolExport.WriteCoverageNotesAsync(
                path, "Super-timeline", source.Evidence, notice, source.Coverage, CancellationToken.None);

            await ActiveCaseContext.LogAsync(source.Case, CustodyAction.DataExported, new
            {
                Tool = "timeline",
                Format = label,
                Path = path,
                Evidence = source.Evidence,
                Events = written,
                applied.From,
                applied.To,
                Filter = new
                {
                    applied.Filter.User,
                    applied.Filter.TextContains,
                    Source = string.Join(", ", applied.SourceTerms),
                    Mitre = applied.Filter.MitreTechnique,
                },
                CoverageNotes = notes,
            }, CancellationToken.None);
            StatusLine = $"Exported {written:N0} events to {path}" +
                         (unapplied ? ". The export used the filters the grid is showing; the changes in the filter boxes have not been applied." : "") +
                         ToolExport.Aftermath(notes, source.Case);
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not export the timeline: {ex.Message}";
        }
    }

    /// <summary>
    /// Reads a folder of evidence into the timeline. The new timeline is assembled away from the
    /// one on screen and swapped in when complete; stopping part-way leaves the timeline exactly
    /// as it was.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task IngestFolderAsync(CancellationToken ct)
    {
        // The events go into the timeline of the case that was open when the command was given.
        var target = _current;
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Pick a folder of evidence to add to the timeline",
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrEmpty(path)) return;

        await IngestPathAsync(path, target, ct);
    }

    /// <summary>Reads <paramref name="path"/> into the timeline on screen, as the command does after the folder picker.</summary>
    internal Task IngestPathAsync(string path, CancellationToken ct) => IngestPathAsync(path, _current, ct);

    private async Task IngestPathAsync(string path, CaseTimeline target, CancellationToken ct)
    {
        IsIngesting = true;
        StatusLine = $"Reading {path}…";
        var progress = new Progress<string>(s =>
        {
            if (IsIngesting)
            {
                StatusLine = $"Reading · {s}";
            }
        });
        try
        {
            var result = await IngestIntoCopyAsync(target.Timeline, path, progress, ct);
            var added = result.Timeline.Count - result.CountBefore;
            target.Timeline = result.Timeline;
            target.Folders.Add(path);
            target.WithoutTime += result.Stats.Skipped;
            var coverage = new ScanCompleteness();
            coverage.Merge(target.Coverage);
            coverage.Merge(result.Stats.Completeness);
            target.Coverage = coverage;
            if (result.Earliest is { } first && result.Latest is { } last)
            {
                // Widen the window so everything just read is visible.
                target.From = AddDaysClamped(first, -1);
                target.To = AddDaysClamped(last, 1);
            }
            IsIngesting = false;
            if (ReferenceEquals(target, _current))
            {
                From = target.From;
                To = target.To;
                OnPropertyChanged(nameof(Timeline));
                ShowCurrent();
                StatusLine = added == 0
                    ? $"No timestamped events were found under {path}. {result.Stats}"
                    : $"Added {added:N0} events from {path} ({result.Stats}). {StatusLine}";
            }
            else
            {
                StatusLine = $"Added {added:N0} events from {path} to the timeline of " +
                             $"{(target.Case is null ? "the work done with no case open" : $"\"{target.Case.Name}\"")}, where the read was started. {DescribeShown(Events.Count, Events.Count, Timeline.Count)}";
            }
            await ActiveCaseContext.LogRunAsync(target.Case, "timeline.ingest", path, "completed", rows: added,
                truncated: !result.Stats.Completeness.IsComplete,
                detail: new { EventsOnTimeline = target.Timeline.Count, Stats = result.Stats.ToString(), RecordsWithoutTime = result.Stats.Skipped },
                coverage: result.Stats.Completeness);
        }
        catch (OperationCanceledException)
        {
            StatusLine = "Stopped. Nothing from this folder was added.";
            await ActiveCaseContext.LogRunAsync(target.Case, "timeline.ingest", path, "stopped", rows: 0);
        }
        catch (Exception ex)
        {
            StatusLine = $"Could not read {path}: {ex.Message}";
            await ActiveCaseContext.LogRunAsync(target.Case, "timeline.ingest", path, "failed", rows: 0, reason: ex.Message);
        }
        finally
        {
            IsIngesting = false;
        }
    }

    internal sealed record IngestResult(
        SuperTimeline Timeline, IngestStats Stats, int CountBefore, DateTimeOffset? Earliest, DateTimeOffset? Latest);

    /// <summary>
    /// Builds a new timeline holding <paramref name="existing"/>'s events plus everything under
    /// <paramref name="folder"/>, without modifying <paramref name="existing"/>. Runs entirely
    /// on the thread pool.
    /// </summary>
    internal static Task<IngestResult> IngestIntoCopyAsync(
        SuperTimeline existing, string folder, IProgress<string>? progress, CancellationToken ct) => Task.Run(async () =>
    {
        var next = new SuperTimeline();
        foreach (var e in existing.Range(DateTimeOffset.MinValue, DateTimeOffset.MaxValue))
        {
            ct.ThrowIfCancellationRequested();
            // Tags are passed through so events are not re-tagged, or tagged differently.
            next.Add(new CarriedEvent(e.Source, e.User, e.Timestamp, e.Summary), e.Tags);
        }
        var before = next.Count;
        var stats = await TimelineIngester.IngestAsync(next, folder, progress, ct);
        ct.ThrowIfCancellationRequested();
        next.Sort();

        DateTimeOffset? earliest = null, latest = null;
        foreach (var e in next.Range(DateTimeOffset.MinValue, DateTimeOffset.MaxValue))
        {
            earliest ??= e.Timestamp;
            latest = e.Timestamp;
        }
        return new IngestResult(next, stats, before, earliest, latest);
    }, ct);

    private static DateTimeOffset AddDaysClamped(DateTimeOffset t, int days)
    {
        try
        {
            return t.AddDays(days);
        }
        catch (ArgumentOutOfRangeException)
        {
            return t;
        }
    }

    /// <summary>Empties the timeline. Evidence is untouched; ingest the folders again to rebuild it.</summary>
    [RelayCommand(CanExecute = nameof(CanUseTimeline))]
    private void Clear()
    {
        _current.Timeline = new SuperTimeline();
        _current.Coverage = new ScanCompleteness();
        _current.Folders.Clear();
        _current.WithoutTime = 0;
        OnPropertyChanged(nameof(Timeline));
        ShowCurrent();
        StatusLine = "Timeline cleared.";
    }

    private sealed record CarriedEvent(string Source, string? User, DateTimeOffset? Timestamp, string Summary)
        : Cinder.Artifacts.ArtifactBase(Source, User, Timestamp, Summary);
}
