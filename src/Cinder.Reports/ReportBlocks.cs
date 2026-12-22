using Markdig;
using Markdig.Extensions.Abbreviations;
using Markdig.Extensions.Footnotes;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Cinder.Reports;

internal enum BlockKind { Paragraph, Heading, ListItem, Quote, Code, Rule }

/// <summary>A stretch of text in one style. <paramref name="Link"/> is an allowed target, for print.</summary>
internal sealed record TextRun(string Text, bool Bold = false, bool Italic = false, bool Code = false, string? Link = null);

/// <summary>
/// One block of an examiner's Markdown, ready for a format that has no Markdown of its own.
/// <see cref="Marker"/> is the text before a list item ("1." for a numbered one) and
/// <see cref="Level"/> how deep the item or heading is, from 1. A table is a block with rows.
/// </summary>
internal sealed record ReportBlock(BlockKind Kind, IReadOnlyList<TextRun> Runs, int Level = 1, string Marker = "")
{
    public IReadOnlyList<IReadOnlyList<string>>? TableRows { get; init; }
}

/// <summary>
/// Reads a section body with the same Markdown parser the HTML export uses, so the PDF and Word
/// exports show the text the examiner meant and not its punctuation and escapes.
/// </summary>
internal static class ReportBlocks
{
    public static IReadOnlyList<ReportBlock> Parse(string? markdown)
    {
        var blocks = new List<ReportBlock>();
        if (!string.IsNullOrWhiteSpace(markdown))
        {
            Walk(Markdown.Parse(markdown, ReportMarkdown.SafePipeline), blocks, 0, quoted: false);
        }
        return blocks;
    }

    private static void Walk(ContainerBlock container, List<ReportBlock> into, int depth, bool quoted)
    {
        foreach (var block in container)
        {
            switch (block)
            {
                case HeadingBlock h:
                    into.Add(new ReportBlock(BlockKind.Heading, Runs(h.Inline), h.Level));
                    break;
                case ParagraphBlock p:
                    into.Add(new ReportBlock(quoted ? BlockKind.Quote : BlockKind.Paragraph, Runs(p.Inline), depth));
                    break;
                case Table t:
                    into.Add(new ReportBlock(BlockKind.Paragraph, []) { TableRows = Rows(t) });
                    break;
                case ListBlock list:
                    var number = int.TryParse(list.OrderedStart, out var start) ? start : 1;
                    foreach (var item in list.OfType<ListItemBlock>())
                    {
                        var before = into.Count;
                        Walk(item, into, depth + 1, quoted);
                        var marker = list.IsOrdered ? $"{number++}." : "\u2022";
                        if (into.Count > before && into[before].Kind == BlockKind.Paragraph && into[before].TableRows is null)
                        {
                            into[before] = into[before] with { Kind = BlockKind.ListItem, Level = depth + 1, Marker = marker };
                        }
                        else
                        {
                            into.Insert(before, new ReportBlock(BlockKind.ListItem, [], depth + 1, marker));
                        }
                    }
                    break;
                case ThematicBreakBlock:
                    into.Add(new ReportBlock(BlockKind.Rule, []));
                    break;
                case QuoteBlock q:
                    Walk(q, into, depth, quoted: true);
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                case LeafBlock leaf when leaf.Inline is null:
                    // Fenced and indented code, and anything else kept as raw lines.
                    into.Add(new ReportBlock(BlockKind.Code, [new TextRun(leaf.Lines.ToString(), Code: true)], depth));
                    break;
                case LeafBlock leaf:
                    into.Add(new ReportBlock(BlockKind.Paragraph, Runs(leaf.Inline), depth));
                    break;
                case ContainerBlock inner:
                    Walk(inner, into, depth, quoted);   // definition lists, footnotes, figures
                    break;
            }
        }
    }

    private static List<IReadOnlyList<string>> Rows(Table table) =>
    [
        .. table.OfType<TableRow>().Select(row => (IReadOnlyList<string>)
        [
            .. row.OfType<TableCell>().Select(cell =>
            {
                var inner = new List<ReportBlock>();
                Walk(cell, inner, 0, quoted: false);
                return string.Join("\n", inner.Select(b => string.Concat(b.Runs.Select(r => r.Text))));
            }),
        ]),
    ];

    private static List<TextRun> Runs(ContainerInline? inline)
    {
        var runs = new List<TextRun>();
        if (inline is not null)
        {
            Collect(inline, runs, new TextRun(""));
        }
        return runs;
    }

    private static void Collect(ContainerInline container, List<TextRun> into, TextRun style)
    {
        void Add(string text, bool code = false)
        {
            var run = style with { Text = text, Code = style.Code || code };
            if (into.Count > 0 && into[^1] is var last && last with { Text = "" } == run with { Text = "" })
            {
                into[^1] = last with { Text = last.Text + text };   // escapes split a value into pieces
            }
            else if (text.Length > 0)
            {
                into.Add(run);
            }
        }

        foreach (var node in container)
        {
            switch (node)
            {
                case LiteralInline literal:
                    Add(literal.Content.ToString());
                    break;
                case CodeInline code:
                    Add(code.Content, code: true);
                    break;
                case LineBreakInline br:
                    Add(br.IsHard ? "\n" : " ");
                    break;
                case HtmlEntityInline entity:
                    Add(entity.Transcoded.ToString());
                    break;
                case AutolinkInline auto:
                    Add(auto.Url);
                    break;
                case TaskList task:
                    Add(task.Checked ? "[x]" : "[ ]");
                    break;
                case FootnoteLink note:
                    if (!note.IsBackLink)
                    {
                        Add($"[{note.Index}]");
                    }
                    break;
                case AbbreviationInline abbreviation:
                    Add(abbreviation.Abbreviation?.Label ?? "");
                    break;
                case HtmlInline html:
                    Add(html.Tag);
                    break;
                case EmphasisInline em:
                    // '*' and '_' only; the other delimiters (sub, sup, mark) keep their text.
                    var isEmphasis = em.DelimiterChar is '*' or '_';
                    Collect(em, into, isEmphasis ? style with { Bold = style.Bold || em.DelimiterCount >= 2, Italic = style.Italic || em.DelimiterCount == 1 } : style);
                    break;
                case LinkInline link:
                    var url = link.GetDynamicUrl?.Invoke() ?? link.Url ?? "";
                    if (link.IsImage)
                    {
                        Add("[image: ");
                        Collect(link, into, style);
                        Add("]");
                        break;
                    }
                    Collect(link, into, style with { Link = url });
                    // On paper the target cannot be hovered over, so it is printed after the text.
                    Add($" ({url})");
                    break;
                case ContainerInline inner:
                    Collect(inner, into, style);
                    break;
            }
        }
    }
}
