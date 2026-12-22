using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using Cinder.App.Services;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Reports;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels;

/// <summary>
/// UI for the report builder. Wraps <see cref="Cinder.Reports.ReportBuilder"/>.
///
/// <para>Everything here belongs to one case. The text is kept in the case file as it is
/// written, and changes with the open case; what the case itself contributes (exhibits,
/// coverage, custody) is read again for every export, and an export that cannot read it fails.</para>
/// </summary>
public sealed partial class ReportsToolViewModel : ViewModelBase
{
    private readonly Func<string> _activeCaseAccessor;

    public IReadOnlyList<ReportTemplate> Templates => ReportTemplates.All;

    [ObservableProperty]
    private ReportTemplate _selectedTemplate;

    [ObservableProperty]
    private string _title = "Untitled report";

    [ObservableProperty]
    private string _examiner = Environment.UserName;

    public ObservableCollection<DraftSection> Sections { get; } = new();

    [ObservableProperty]
    private DraftSection? _selectedSection;

    [ObservableProperty]
    private string _previewMarkdown = "";

    [ObservableProperty]
    private string? _lastExportPath;

    [ObservableProperty]
    private string? _statusLine;

    /// <summary>Bookmarks loaded from the active case, in creation order.</summary>
    public ObservableCollection<Bookmark> Bookmarks { get; } = new();

    /// <summary>What the preview shows of the open case. Null when nothing is loaded.</summary>
    private CaseReport? _loaded;

    /// <summary>The case file <see cref="_loaded"/> was read from. A copy of a case has the same id.</summary>
    private CaseSession? _loadedFrom;
    private int _bookmarkLoadSerial;

    /// <summary>When set, the report has an "Exhibits" section with one exhibit per bookmark.</summary>
    [ObservableProperty]
    private bool _includeBookmarks = true;

    /// <summary>When set, the report has a "Chain of custody" section.</summary>
    [ObservableProperty]
    private bool _includeCustody = true;

    [ObservableProperty]
    private string _bookmarkSummary = "No bookmarks loaded.";

    partial void OnIncludeBookmarksChanged(bool value) => Refresh();

    partial void OnIncludeCustodyChanged(bool value) => Refresh();

    /// <summary>Reads the active case's bookmarks so they can become exhibits.</summary>
    [RelayCommand]
    private Task LoadBookmarksAsync(CancellationToken ct) => SyncBookmarksAsync(ct);

    /// <summary>
    /// Reads the open case again (or clears, when no case is open) and refreshes the preview.
    /// A slower earlier load cannot overwrite a later one.
    /// </summary>
    internal async Task SyncBookmarksAsync(CancellationToken ct)
    {
        var serial = ++_bookmarkLoadSerial;
        var session = ActiveCaseContext.Current;
        Bookmarks.Clear();
        _loaded = null;
        if (session?.Path is null)
        {
            BookmarkSummary = "Open a case to add its bookmarks as exhibits.";
            Refresh();
            return;
        }
        try
        {
            var loaded = await ReadCaseAsync(session, ct);
            if (serial != _bookmarkLoadSerial)
            {
                return;
            }
            _loaded = loaded;
            _loadedFrom = session;
            foreach (var b in loaded.Bookmarks)
            {
                Bookmarks.Add(b);
            }
            BookmarkSummary = Bookmarks.Count == 0
                ? $"No bookmarks in {session.Name} yet. Select a row in any tool and choose Bookmark."
                : $"{Bookmarks.Count} bookmark{(Bookmarks.Count == 1 ? "" : "s")} from {session.Name}";
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            if (serial != _bookmarkLoadSerial)
            {
                return;
            }
            BookmarkSummary = $"Could not read {session.Name}: {ex.Message} A report cannot be exported until this is fixed.";
        }
        Refresh();
    }

    private static async Task<CaseReport> ReadCaseAsync(CaseSession session, CancellationToken ct)
    {
        var report = await Task.Run(() => CaseReport.ReadAsync(CaseStore.OpenReadOnly(session.Path!), ct: ct), ct);
        return report.Case.Id == session.Id
            ? report
            : throw new InvalidDataException("The case file now holds a different case.");
    }

    // ---- the draft --------------------------------------------------------------------------

    /// <summary>The case the text on screen belongs to. Null for text written with no case open.</summary>
    private CaseSession? _draftCase;

    /// <summary>The draft as last loaded or saved, to tell whether there is anything to save.</summary>
    private ReportDraft? _savedDraft;

    /// <summary>What was written with no case open. It is kept for this run only and never moves into a case.</summary>
    private ReportDraft? _caselessDraft;

    /// <summary>The saved text could not be read, so it must not be written over.</summary>
    private bool _draftUnreadable;
    private bool _loadingDraft;
    private int _draftSaveSerial;

    /// <summary>The report as it stands on screen.</summary>
    internal ReportDraft CurrentDraft() => new(Title, Examiner, SelectedTemplate.Id,
        [.. Sections.Select(s => new ReportDraftSection(s.Title, s.Body))], IncludeBookmarks, IncludeCustody);

    private static bool Same(ReportDraft? a, ReportDraft? b) =>
        a is not null && b is not null && a with { Sections = [] } == b with { Sections = [] } && a.Sections.SequenceEqual(b.Sections);

    private void OnActiveCaseChanged(CaseSession? session)
    {
        SaveDraft();
        ShowDraftOf(session);
        _ = SyncBookmarksAsync(CancellationToken.None);
    }

    /// <summary>Puts the text of <paramref name="session"/> on screen, or a blank report when it has none.</summary>
    private void ShowDraftOf(CaseSession? session)
    {
        _draftCase = session?.Path is null ? null : session;
        _draftUnreadable = false;
        ReportDraft? draft = null;
        if (_draftCase is null)
        {
            draft = _caselessDraft;
        }
        else
        {
            try
            {
                draft = new ReportDraftStore(CaseStore.OpenReadOnly(_draftCase.Path!)).Load(_draftCase.Id);
            }
            catch (Exception ex)
            {
                _draftUnreadable = true;
                StatusLine = $"{ex.Message} What you write now will not be saved, so that the old text is not lost.";
            }
        }

        _loadingDraft = true;
        try
        {
            Title = draft?.Title ?? "Untitled report";
            Examiner = draft?.Examiner ?? _draftCase?.Examiner ?? Environment.UserName;
            IncludeBookmarks = draft?.IncludeBookmarks ?? true;
            IncludeCustody = draft?.IncludeCustody ?? true;
            SelectedTemplate = Templates.FirstOrDefault(t => t.Id == draft?.Template) ?? Templates[0];
            Sections.Clear();
            if (draft is { Sections.Count: > 0 })
            {
                foreach (var s in draft.Sections)
                {
                    Sections.Add(new DraftSection { Title = s.Title, Body = s.Body });
                }
                SelectedSection = Sections[0];
            }
            else
            {
                ApplyTemplate(SelectedTemplate);
            }
        }
        finally
        {
            _loadingDraft = false;
        }
        _savedDraft = CurrentDraft();
        _loaded = null;
        Bookmarks.Clear();
        Refresh();
    }

    /// <summary>
    /// Writes the text into the case it belongs to, if it changed. Never throws; a failure is
    /// shown, because the examiner believes the text is safe.
    /// </summary>
    internal void SaveDraft()
    {
        _draftSaveSerial++;
        var draft = CurrentDraft();
        if (_draftUnreadable || Same(draft, _savedDraft))
        {
            return;
        }
        if (_draftCase is not { Path: { } path } session)
        {
            _caselessDraft = draft;
            _savedDraft = draft;
            return;
        }
        try
        {
            if (!File.Exists(path))
            {
                // Opening it would create an empty file under the case's name.
                throw new FileNotFoundException($"{path} is no longer there.");
            }
            new ReportDraftStore(new CaseStore(path)).Save(session.Id, draft);
            _savedDraft = draft;
        }
        catch (Exception ex)
        {
            StatusLine = $"The report text could not be saved in {session.Name}: {ex.Message}";
            ShellNotice.Error(StatusLine);
        }
    }

    /// <summary>Saves shortly after the last change, so typing does not write the file at every key.</summary>
    private async void SaveDraftSoonAsync()
    {
        if (_loadingDraft)
        {
            return;
        }
        var serial = ++_draftSaveSerial;
        await Task.Delay(TimeSpan.FromSeconds(1));
        if (serial == _draftSaveSerial)
        {
            SaveDraft();
        }
    }

    private void OnSectionsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (DraftSection s in e.NewItems ?? Array.Empty<DraftSection>())
        {
            s.PropertyChanged += (_, _) => SaveDraftSoonAsync();
        }
        SaveDraftSoonAsync();
    }

    protected override void OnPropertyChanged(PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Title) or nameof(Examiner) or nameof(SelectedTemplate) or nameof(IncludeBookmarks) or nameof(IncludeCustody))
        {
            SaveDraftSoonAsync();
        }
    }

    public ReportsToolViewModel(Func<string> activeCaseAccessor)
    {
        _activeCaseAccessor = activeCaseAccessor ?? throw new ArgumentNullException(nameof(activeCaseAccessor));
        _selectedTemplate = ReportTemplates.All[0];
        Sections.CollectionChanged += OnSectionsChanged;
        ShowDraftOf(ActiveCaseContext.Current);

        // Exhibits follow the open case: reload when it changes, and when the Reports tool is
        // opened (bookmarks may have been added in other tools since).
        ActiveCaseContext.Changed += OnActiveCaseChanged;
        Tools.ToolViewModel.ToolSelected += tool =>
        {
            if (tool.Kind == "reports")
            {
                _ = SyncBookmarksAsync(CancellationToken.None);
            }
        };
        if (ActiveCaseContext.Current is not null)
        {
            _ = SyncBookmarksAsync(CancellationToken.None);
        }
        if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IControlledApplicationLifetime lifetime)
        {
            lifetime.Exit += (_, _) => SaveDraft();
        }
    }

    partial void OnSelectedTemplateChanged(ReportTemplate value)
    {
        if (_loadingDraft)
        {
            return;
        }
        ApplyTemplate(value);
        Refresh();
    }

    /// <summary>
    /// Switches to a template's sections without throwing away what the examiner wrote. A
    /// section whose title exists in the new template keeps its text there; any other section
    /// that has text is carried over after the template's own.
    /// </summary>
    private void ApplyTemplate(ReportTemplate template)
    {
        var written = Sections.Where(s => !string.IsNullOrWhiteSpace(s.Body)).ToList();
        Sections.Clear();
        foreach (var name in template.DefaultSections)
        {
            var kept = written.FirstOrDefault(s => string.Equals(s.Title, name, StringComparison.OrdinalIgnoreCase));
            if (kept is not null)
            {
                written.Remove(kept);
            }
            Sections.Add(new DraftSection { Title = name, Body = kept?.Body ?? "" });
        }
        foreach (var extra in written)
        {
            Sections.Add(extra);
        }
        if (Sections.Count == 0)
        {
            Sections.Add(new DraftSection { Title = "Notes", Body = "" });
        }
        SelectedSection = Sections[0];
    }

    [RelayCommand]
    private void AddSection()
    {
        var s = new DraftSection { Title = $"Section {Sections.Count + 1}", Body = "" };
        Sections.Add(s);
        SelectedSection = s;
        Refresh();
    }

    [RelayCommand]
    private void RemoveSection(DraftSection? section)
    {
        if (section is null) return;
        Sections.Remove(section);
        SelectedSection = Sections.Count > 0 ? Sections[0] : null;
        Refresh();
    }

    /// <summary>The most text the preview pane is given; laying out a long custody log would freeze it.</summary>
    internal const int MaxPreviewLength = 60_000;

    [RelayCommand]
    private void Refresh()
    {
        if (_loadingDraft)
        {
            return;
        }
        // Only what was read from the case this report is for. Anything left over from another
        // case is ignored here and replaced as soon as the reload finishes.
        var forOpenCase = ActiveCaseContext.Current?.IsSameCase(_loadedFrom) == true ? _loaded : null;
        var markdown = CaseReportComposer.Compose(CurrentDraft(), forOpenCase, _activeCaseAccessor()).ToMarkdown();
        PreviewMarkdown = markdown.Length <= MaxPreviewLength
            ? markdown
            : markdown[..MaxPreviewLength] + "\n\n(The preview stops here. The exported report has all of it.)";
    }

    [RelayCommand]
    private async Task ExportAsync(string format)
    {
        // The report being exported is the one on screen now, for the case that is open now,
        // even if the examiner switches case while the save dialog is up.
        var session = ActiveCaseContext.Current;
        var draft = CurrentDraft();
        if (string.IsNullOrEmpty(format))
        {
            return;
        }
        var (extension, fmt) = format switch
        {
            "html" => ("html", ReportFormat.Html),
            "pdf" => ("pdf", ReportFormat.PdfA),
            "json" => ("json", ReportFormat.JsonPlaybook),
            "docx" => ("docx", ReportFormat.Docx),
            _ => ("md", ReportFormat.Markdown),
        };
        var path = await Tools.ToolDialog.SaveFileAsync("Export report", $"report.{extension}", extension);
        if (!string.IsNullOrEmpty(path))
        {
            await ExportToAsync(session, draft, fmt, path);
        }
    }

    /// <summary>
    /// Writes the report and records it, with the SHA-256 of the file, in the custody log. If
    /// the case cannot be read nothing is written: a report without its exhibits looks finished.
    /// </summary>
    internal async Task ExportToAsync(CaseSession? session, ReportDraft draft, ReportFormat format, string path)
    {
        SaveDraft();
        CaseReport? report = null;
        if (session?.Path is not null)
        {
            try
            {
                report = await ReadCaseAsync(session, CancellationToken.None);
            }
            catch (Exception ex)
            {
                StatusLine = $"Nothing was exported. The bookmarks and custody log of {session.Name} could not be read: {ex.Message}";
                return;
            }
        }
        try
        {
            var actual = await new ReportExporter().ExportAsync(
                CaseReportComposer.Compose(draft, report, session?.Name ?? _activeCaseAccessor()), format, path);
            LastExportPath = actual;
            var details = await CaseReportComposer.DescribeExportAsync(draft, report, format, actual);
            var recorded = await ActiveCaseContext.LogAsync(session, CustodyAction.ReportExported, details);

            StatusLine = (format == ReportFormat.PdfA ? $"Exported to {actual} as PDF/A-2b." : $"Exported to {actual}.")
                + (recorded ? " Its SHA-256 is in the custody log."
                    : session is null ? " No case is open, so the export is not recorded anywhere."
                    : " The export could NOT be recorded in the custody log.")
                + (report is { Custody.Failed: true } ? " Warning: the custody log of this case does not check out, and the report says so if it includes the custody section. Open Chain of custody to see why." : "");
        }
        catch (Exception ex)
        {
            StatusLine = DescribeExportFailure(format, path, ex);
        }
    }

    /// <summary>
    /// The status line when an export fails: which file was not written, in which format, and
    /// why, in words. For PDF it also says that nothing lesser was written in its place: a PDF
    /// export is PDF/A-2b or it is an error, never a quiet fallback to an ordinary PDF.
    /// </summary>
    internal static string DescribeExportFailure(ReportFormat format, string path, Exception ex)
    {
        var what = format switch
        {
            ReportFormat.PdfA => "the PDF (PDF/A-2b)",
            ReportFormat.Pdf => "the PDF",
            ReportFormat.Docx => "the Word document",
            ReportFormat.Html => "the HTML page",
            ReportFormat.JsonPlaybook => "the JSON file",
            _ => "the Markdown file",
        };
        var reason = ex switch
        {
            UnauthorizedAccessException => "Cinder is not allowed to write to that location. Choose a folder you can save to.",
            DirectoryNotFoundException => "the folder no longer exists. Choose another location.",
            IOException io when io.Message.Contains("being used by another process", StringComparison.OrdinalIgnoreCase)
                => "the file is open in another program. Close it there and export again.",
            IOException io => io.Message,
            // The exporter wraps the PDF engine's error; the innermost message is the cause.
            _ => Innermost(ex).Message,
        };
        var tail = format == ReportFormat.PdfA
            ? " Cinder does not fall back to an ordinary PDF, so there is no PDF to use. Export as Word or HTML if you need the report now."
            : "";
        return $"Could not write {what} to {path}: {reason.TrimEnd('.')}.{tail}";
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null)
        {
            ex = ex.InnerException;
        }
        return ex;
    }
}

public sealed partial class DraftSection : ViewModelBase
{
    [ObservableProperty]
    private string _title = "";

    [ObservableProperty]
    private string _body = "";
}
