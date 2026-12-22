using System.Globalization;
using System.Text.RegularExpressions;
using QuestPDF.Drawing.Exceptions;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Cinder.Reports;

/// <summary>
/// In-process PDF rendering for a <see cref="Report"/>. Built on top of QuestPDF so reports
/// generate without an external converter (no wkhtmltopdf, no Chromium headless). The layout
/// is intentionally court-clean: title page, section bodies, exhibit index, and a footer with
/// case metadata on every page.
/// </summary>
internal sealed partial class QuestPdfDocument : IDocument
{
    private const string Accent = "#FF7A1A";

    private readonly Report _report;
    private readonly bool _pdfA;
    private readonly IReadOnlySet<int> _unprintable;

    private QuestPdfDocument(Report report, bool pdfA, IReadOnlySet<int> unprintable)
    {
        _unprintable = unprintable;
        _report = report;
        _pdfA = pdfA;
    }

    /// <summary>
    /// With <paramref name="pdfA"/> the file is written as PDF/A-2b: fonts embedded, XMP
    /// metadata and an output intent present, nothing that an archive would reject.
    /// </summary>
    public static void Save(Report report, string outputPath, bool pdfA)
    {
        // The engine names the characters no installed font can draw. Each round adds what it
        // named, so this ends; an error that names nothing new is a real one.
        QuestPDF.Settings.CheckIfAllTextGlyphsAreAvailable = true;
        var unprintable = new HashSet<int>();
        while (true)
        {
            try
            {
                lock (OneAtATime)
                {
                    new QuestPdfDocument(report, pdfA, unprintable).GeneratePdf(outputPath);
                }
                return;
            }
            catch (DocumentDrawingException ex)
            {
                var named = MissingGlyph().Matches(ex.Message)
                    .Select(m => int.Parse(m.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToList();
                if (!named.Aggregate(false, (added, c) => unprintable.Add(c) || added))
                {
                    throw;
                }
            }
        }
    }

    /// <summary>
    /// Two documents drawn at the same moment can cost one of them the text table of a font: the
    /// page looks right, and searching or copying misses every word in that font.
    /// </summary>
    private static readonly Lock OneAtATime = new();

    [GeneratedRegex(@"U-([0-9A-Fa-f]{4,6})\b")]
    private static partial Regex MissingGlyph();

    /// <summary>
    /// Tried in order for each character, so names in other scripts print on a computer that
    /// has a font for them. The first is the look of the report; the rest cover Windows, Linux
    /// and macOS.
    /// </summary>
    private static readonly string[] TextFonts =
    [
        "Helvetica", "Arial", "Segoe UI", "Liberation Sans", "DejaVu Sans", "Noto Sans",
        "Microsoft YaHei", "Yu Gothic", "Malgun Gothic", "Noto Sans CJK SC", "PingFang SC", "Hiragino Sans", "Apple SD Gothic Neo",
        "Nirmala UI", "Leelawadee UI", "Noto Sans Arabic", "Noto Sans Hebrew", "Noto Sans Thai", "Noto Sans Devanagari",
        "Segoe UI Symbol", "Segoe UI Emoji", "Noto Color Emoji", "Apple Color Emoji",
    ];

    private static readonly string[] MonoFonts = ["Consolas", "Courier New", "Liberation Mono", "DejaVu Sans Mono", .. TextFonts];

    public DocumentSettings GetSettings() => _pdfA
        ? new DocumentSettings { PDFA_Conformance = PDFA_Conformance.PDFA_2B }
        : DocumentSettings.Default;

    public DocumentMetadata GetMetadata() => new()
    {
        Title = _report.Title,
        Author = _report.Examiner,
        Subject = $"Cinder report, case {_report.CaseName}",
        Creator = "Cinder, github.com/AffluentMods/cinder",
        Producer = "Cinder, QuestPDF",
        Keywords = "forensics,cinder,report",
        CreationDate = _report.CreatedUtc,
        ModifiedDate = _report.CreatedUtc,
        Language = "en-US",
    };

    public void Compose(IDocumentContainer container)
    {
        container.Page(page =>
        {
            page.Margin(40);
            page.Size(PageSizes.Letter);
            page.DefaultTextStyle(x => x.FontFamily(TextFonts).FontSize(11).LineHeight(1.35f));
            page.PageColor(Colors.White);

            page.Header().Element(ComposeHeader);
            page.Content().Element(ComposeContent);
            page.Footer().Element(ComposeFooter);
        });
    }

    private void ComposeHeader(IContainer container)
    {
        container.PaddingBottom(8).BorderBottom(0.75f).BorderColor(Colors.Grey.Lighten2).Row(row =>
        {
            row.RelativeItem().Column(col =>
            {
                col.Item().Text(V(_report.Title)).FontSize(13).SemiBold();
                col.Item().Text(V($"Case: {_report.CaseName}"))
                    .FontSize(9).FontColor(Colors.Grey.Darken1);
            });
            row.ConstantItem(170).AlignRight().Column(col =>
            {
                col.Item().Text("CINDER")
                    .FontSize(9).LetterSpacing(0.2f).FontColor("#FF7A1A").SemiBold();
                col.Item().Text(ReportText.Utc(_report.CreatedUtc))
                    .FontSize(9).FontColor(Colors.Grey.Darken1);
            });
        });
    }

    private void ComposeContent(IContainer container)
    {
        container.PaddingVertical(14).Column(col =>
        {
            col.Spacing(10);

            // Cover / metadata block.
            col.Item().Element(c => c.PaddingBottom(8).Column(meta =>
            {
                meta.Spacing(2);
                meta.Item().Text(V(_report.Title)).FontSize(22).SemiBold();
                meta.Item().Text(V($"Template: {ReportTemplates.NameOf(_report.TemplateId)}"))
                    .FontSize(10).FontColor(Colors.Grey.Darken2);
                meta.Item().PaddingTop(8).Row(r =>
                {
                    r.RelativeItem().Column(lhs =>
                    {
                        lhs.Spacing(1);
                        lhs.Item().Text("CASE").FontSize(8).LetterSpacing(0.15f).FontColor(Colors.Grey.Darken1);
                        lhs.Item().Text(V(_report.CaseName)).FontSize(11);
                    });
                    r.RelativeItem().Column(rhs =>
                    {
                        rhs.Spacing(1);
                        rhs.Item().Text("EXAMINER").FontSize(8).LetterSpacing(0.15f).FontColor(Colors.Grey.Darken1);
                        rhs.Item().Text(V(_report.Examiner)).FontSize(11);
                    });
                    r.RelativeItem().Column(rt =>
                    {
                        rt.Spacing(1);
                        rt.Item().Text("CREATED").FontSize(8).LetterSpacing(0.15f).FontColor(Colors.Grey.Darken1);
                        rt.Item().Text(ReportText.Utc(_report.CreatedUtc)).FontSize(11);
                    });
                });
            }));

            // Sections.
            foreach (var section in _report.Sections)
            {
                col.Item().Element(c => RenderSection(c, section));
            }

            // Exhibit index, drawn from every section's exhibit list.
            var allExhibits = _report.Sections.SelectMany(s => s.Exhibits).ToList();
            if (allExhibits.Count > 0)
            {
                col.Item().PaddingTop(12).Element(c => RenderExhibitIndex(c, allExhibits));
            }
        });
    }

    /// <summary>
    /// Text as it may be printed. Hidden characters, and characters no font on this computer
    /// has, are written out as <c>[U+E123]</c> rather than printed as an empty box.
    /// </summary>
    private string V(string? text) => ReportText.Visible(text, _unprintable).Replace("\t", "    ", StringComparison.Ordinal);

    private void RenderSection(IContainer container, ReportSection section)
    {
        container.PaddingTop(6).Column(col =>
        {
            col.Spacing(4);
            col.Item().Text(V(section.Title)).FontSize(15).SemiBold().FontColor(Accent);
            RenderMarkdown(col, section.MarkdownBody);
            foreach (var table in section.Tables ?? [])
            {
                // Keep the title with the start of its table.
                col.Item().EnsureSpace(80).PaddingTop(6).Text(V(table.Title)).FontSize(12).SemiBold();
                col.Item().Element(c => RenderTable(c, table.Headers, table.Rows));
            }
            foreach (var e in section.Exhibits)
            {
                col.Item().PaddingTop(4)
                    .Background(Colors.Grey.Lighten4)
                    .Border(0.5f).BorderColor(Colors.Grey.Lighten2)
                    .Padding(8)
                    .Column(c =>
                    {
                        c.Spacing(2);
                        c.Item().Text(V($"{e.Id}: {e.Title}")).SemiBold().FontSize(10.5f);
                        RenderMarkdown(c, e.Description);
                        foreach (var field in ReportBuilder.FieldsOf(e, _report.Examiner))
                        {
                            c.Item().Text(t =>
                            {
                                t.DefaultTextStyle(x => x.FontSize(9));
                                t.Span(V(field.Name) + ": ").FontColor(Colors.Grey.Darken2).SemiBold();
                                t.Span(V(field.Value)).FontFamily(MonoFonts);
                            });
                        }
                    });
            }
        });
    }

    private void RenderMarkdown(ColumnDescriptor col, string? markdown)
    {
        foreach (var block in ReportBlocks.Parse(markdown))
        {
            if (block.TableRows is { Count: > 0 } rows)
            {
                col.Item().Element(c => RenderTable(c, rows[0], [.. rows.Skip(1)]));
                continue;
            }
            if (block.Kind == BlockKind.Rule)
            {
                col.Item().PaddingVertical(4).LineHorizontal(0.5f).LineColor(Colors.Grey.Lighten1);
                continue;
            }

            var indent = block.Kind is BlockKind.Quote ? 14 : 14f * block.Level;
            if (block.Kind == BlockKind.ListItem)
            {
                col.Item().PaddingLeft(indent - 14).Row(row =>
                {
                    row.ConstantItem(18).Text(block.Marker);
                    row.RelativeItem().Text(t => Spans(t, block.Runs));
                });
                continue;
            }
            var item = block.Kind == BlockKind.Heading ? col.Item().PaddingTop(4) : col.Item().PaddingLeft(indent);
            item.Text(t =>
            {
                if (block.Kind == BlockKind.Heading)
                {
                    t.DefaultTextStyle(x => x.FontSize(block.Level <= 2 ? 13 : 12).SemiBold());
                }
                else if (block.Kind == BlockKind.Quote)
                {
                    t.DefaultTextStyle(x => x.FontColor(Colors.Grey.Darken2));
                }
                Spans(t, block.Runs);
            });
        }
    }

    private void Spans(TextDescriptor t, IReadOnlyList<TextRun> runs)
    {
        foreach (var run in runs)
        {
            var span = t.Span(V(run.Text));
            if (run.Bold)
            {
                span.Bold();
            }
            if (run.Italic)
            {
                span.Italic();
            }
            if (run.Code)
            {
                span.FontFamily(MonoFonts).FontSize(9.5f);
            }
        }
    }

    private void RenderTable(IContainer container, IReadOnlyList<string> headers, IReadOnlyList<IReadOnlyList<string>> rows)
    {
        var columns = Math.Max(1, Math.Max(headers.Count, rows.Count == 0 ? 0 : rows.Max(r => r.Count)));
        container.Border(0.5f).BorderColor(Colors.Grey.Lighten2).Table(table =>
        {
            table.ColumnsDefinition(c =>
            {
                for (var i = 0; i < columns; i++)
                {
                    // Give the columns with more to say more room, within reason.
                    var widest = rows.Take(200).Select(r => i < r.Count ? r[i].Length : 0).Append(i < headers.Count ? headers[i].Length : 0).Max();
                    c.RelativeColumn(Math.Clamp(widest, 10, 48));
                }
            });
            table.Header(h =>
            {
                for (var i = 0; i < columns; i++)
                {
                    h.Cell().Background(Colors.Grey.Lighten3).PaddingVertical(4).PaddingHorizontal(5)
                        .Text(V(i < headers.Count ? headers[i] : "")).FontSize(8.5f).SemiBold();
                }
            });
            foreach (var row in rows)
            {
                for (var i = 0; i < columns; i++)
                {
                    table.Cell().BorderTop(0.5f).BorderColor(Colors.Grey.Lighten3).PaddingVertical(3).PaddingHorizontal(5)
                        .Text(V(i < row.Count ? row[i] : "")).FontSize(8.5f);
                }
            }
        });
    }

    private void RenderExhibitIndex(IContainer container, IReadOnlyList<Exhibit> exhibits)
    {
        container.Column(col =>
        {
            col.Spacing(4);
            col.Item().Text("Exhibit Index").FontSize(15).SemiBold().FontColor(Accent);
            col.Item().Element(c => RenderTable(c, ["ID", "Title", "Type", "Recorded", "SHA-256"],
                [.. exhibits.Select(e => (IReadOnlyList<string>)[e.Id, e.Title, e.Kind.ToString(), ReportText.Utc(e.CapturedUtc), e.Sha256 ?? "none"])]));
        });
    }

    private void ComposeFooter(IContainer container)
    {
        container.PaddingTop(8).BorderTop(0.5f).BorderColor(Colors.Grey.Lighten2).Row(row =>
        {
            row.RelativeItem().Text(V($"Cinder · {_report.CaseName} · {_report.Examiner}"))
                .FontSize(8).FontColor(Colors.Grey.Darken1);
            row.ConstantItem(140).AlignRight().Text(t =>
            {
                t.DefaultTextStyle(s => s.FontSize(8).FontColor(Colors.Grey.Darken1));
                t.Span("Page ");
                t.CurrentPageNumber();
                t.Span(" of ");
                t.TotalPages();
            });
        });
    }
}
