using Lucene.Net.Analysis;
using Lucene.Net.Index;
using Lucene.Net.QueryParsers.Classic;
using Lucene.Net.Search;
using Lucene.Net.Search.Spans;

namespace Cinder.Search;

/// <summary>What the examiner typed, as a query for files and one for the passages to quote from them.</summary>
/// <param name="Files">Matches the files.</param>
/// <param name="Passages">Matches passages with any of the words; null when no word was asked for in the text.</param>
internal sealed record SearchQuery(Query Files, Query? Passages)
{
    private static readonly string[] Fields = ["text", "path", "summary", "tags", "user", "source"];

    public static SearchQuery Parse(string query, bool syntax, EvidenceAnalyzer analyzer) =>
        syntax ? Advanced(query, analyzer) : Plain(query, analyzer);

    private const int WordsInStar = 5;

    // ---------------------------------------------------------------- as it is written ----

    private static SearchQuery Plain(string query, EvidenceAnalyzer analyzer)
    {
        var groups = new List<List<Query>>();       // every group must match; any one of a group will do
        var passages = new BooleanQuery();
        var orPending = false;
        foreach (var (word, quoted) in Split(query))
        {
            if (!quoted && word is "AND" or "OR")
            {
                orPending = word == "OR" && groups.Count > 0;
                continue;
            }
            var any = new BooleanQuery();
            foreach (var field in Fields)
            {
                if (Sequence(field, word, quoted, analyzer) is { } q)
                {
                    any.Add(q, Occur.SHOULD);
                }
            }
            if (any.Clauses.Count == 0)
            {
                continue;       // punctuation on its own
            }
            passages.Add(Sequence("passage", word, quoted, analyzer)!, Occur.SHOULD);
            if (!orPending)
            {
                groups.Add([]);
            }
            groups[^1].Add(any);
            orPending = false;
        }
        if (groups.Count == 0)
        {
            throw new FormatException("there is no letter or digit in it to search for.");
        }

        var all = new BooleanQuery();
        foreach (var group in groups)
        {
            var choice = new BooleanQuery();
            group.ForEach(q => choice.Add(q, Occur.SHOULD));
            all.Add(choice, Occur.MUST);
        }
        return new SearchQuery(all, passages);
    }

    /// <summary>Words at spaces, with "quoted text" kept in one piece. A missing closing quote ends at the end.</summary>
    private static IEnumerable<(string Word, bool Quoted)> Split(string query)
    {
        var at = 0;
        while (at < query.Length)
        {
            if (char.IsWhiteSpace(query[at]))
            {
                at++;
                continue;
            }
            var quoted = query[at] is '"' or '\u201C' or '\u201D';
            var from = quoted ? at + 1 : at;
            var to = from;
            while (to < query.Length && !(quoted ? query[to] is '"' or '\u201C' or '\u201D' : char.IsWhiteSpace(query[to]) || query[to] == '"'))
            {
                to++;
            }
            yield return (query[from..to], quoted);
            at = quoted ? to + 1 : to;
        }
    }

    /// <summary>
    /// The parts of one word next to each other, in order: <c>evil.com</c> is "evil" then "com".
    /// Outside quotes a * stands for any letters and digits. Null when there is nothing in it.
    /// </summary>
    private static Query? Sequence(string field, string word, bool quoted, EvidenceAnalyzer analyzer)
    {
        if (quoted || !word.Contains('*'))
        {
            var parts = analyzer.Words(word);
            if (parts.Count <= 1)
            {
                return parts.Count == 0 ? null : new TermQuery(new Term(field, parts[0].Word));
            }
            var phrase = new PhraseQuery();
            foreach (var part in parts)
            {
                phrase.Add(new Term(field, part.Word));
            }
            return phrase;
        }

        // A * touching a part belongs to it, so report*.docx is "report..." then "docx". The
        // analyser would drop it, so it travels as a letter no evidence contains.
        const char star = '\uFFFF';
        const char stand = '\uA7F7';
        var patterns = analyzer.Words(word.Replace('*', stand)).Select(p => p.Word.Replace(stand, star)).ToList();
        if (patterns.Count == 0)
        {
            return null;
        }
        if (patterns.All(p => p.All(c => c == star)))
        {
            throw new FormatException("a * needs at least one letter or digit beside it.");
        }
        var clauses = patterns.Select(p => p.Contains(star)
            ? (Query)new WildcardQuery(new Term(field, p.Replace(star, '*')))
            : new TermQuery(new Term(field, p))).ToList();
        if (clauses.Count == 1)
        {
            if (clauses[0] is WildcardQuery w && field == "passage")
            {
                w.MultiTermRewriteMethod = new MultiTermQuery.TopTermsScoringBooleanQueryRewrite(64);
            }
            return clauses[0];
        }
        var spans = clauses.Select(SpanQuery (c) => c is WildcardQuery w
            ? new SpanMultiTermQueryWrapper<WildcardQuery>(w)
            : new SpanTermQuery(((TermQuery)c).Term)).ToArray();
        // quart*.docx has to find quarterly_report.docx, so the * may take in a few more words.
        return new SpanNearQuery(spans, WordsInStar, inOrder: true);
    }

    // ------------------------------------------------------------------- Lucene syntax ----

    private static SearchQuery Advanced(string query, EvidenceAnalyzer analyzer)
    {
        try
        {
            var files = new Parser(analyzer, passages: false).Parse(query);
            if (files is BooleanQuery { Clauses.Count: 0 })
            {
                throw new FormatException("there is no letter or digit in it to search for.");
            }
            if (files is BooleanQuery only && only.Clauses.All(c => c.IsProhibited))
            {
                // Lucene answers "NOT x" on its own with nothing; it means everything without x.
                only.Add(new MatchAllDocsQuery(), Occur.MUST);
            }
            var passages = new Parser(analyzer, passages: true).Parse(query);
            return new SearchQuery(files, passages is BooleanQuery { Clauses.Count: 0 } ? null : passages);
        }
        catch (ParseException ex)
        {
            // The parser wraps what the overrides below throw; the inner one says it plainly.
            throw new FormatException((ex.InnerException as ParseException ?? ex).Message, ex);
        }
    }

    /// <summary>
    /// The classic parser over all fields, with one change that matters for evidence: a field
    /// that does not exist is an error. Lucene would search it, find nothing, and
    /// <c>filename:report</c> would read as "there is no such file".
    /// </summary>
    private sealed class Parser : MultiFieldQueryParser
    {
        private readonly bool _passages;

        public Parser(Analyzer analyzer, bool passages)
            : base(CaseIndex.Version, passages ? ["passage"] : Fields, analyzer)
        {
            _passages = passages;
            DefaultOperator = passages ? Operator.OR : Operator.AND;
            AutoGeneratePhraseQueries = true;
            AllowLeadingWildcard = true;
            if (passages)
            {
                MultiTermRewriteMethod = new MultiTermQuery.TopTermsScoringBooleanQueryRewrite(64);
            }
        }

        /// <summary>Runs <paramref name="make"/> on the real field name, or returns null for a field passages do not have.</summary>
        private Query? In(string? field, Func<string?, Query?> make)
        {
            if (field is not null && !Fields.Contains(field) && !(_passages && field == "passage"))
            {
                throw new ParseException($"there is no field \"{field}\". The fields are {string.Join(", ", Fields)}. To search for a colon, put the words in quotes.");
            }
            if (!_passages || field is null or "passage")
            {
                return make(field);
            }
            return field == "text" ? make("passage") : null;
        }

        protected override Query? GetFieldQuery(string? field, string queryText, bool quoted) => In(field, f => base.GetFieldQuery(f, queryText, quoted));
        protected override Query? GetFieldQuery(string? field, string queryText, int slop) => In(field, f => base.GetFieldQuery(f, queryText, slop));
        protected override Query? GetFuzzyQuery(string? field, string termStr, float minSimilarity) => In(field, f => base.GetFuzzyQuery(f, termStr, minSimilarity));
        protected override Query? GetPrefixQuery(string? field, string termStr) => In(field, f => base.GetPrefixQuery(f, termStr));
        protected override Query? GetWildcardQuery(string? field, string termStr) =>
            field == "*" && termStr == "*"
                ? _passages ? null : new MatchAllDocsQuery()
                : In(field, f => base.GetWildcardQuery(f, termStr));
        protected override Query? GetRangeQuery(string? field, string part1, string part2, bool startInclusive, bool endInclusive) =>
            In(field, f => base.GetRangeQuery(f, part1, part2, startInclusive, endInclusive));
        protected override Query? GetRegexpQuery(string? field, string termStr) => In(field, f => base.GetRegexpQuery(f, termStr));
    }
}
