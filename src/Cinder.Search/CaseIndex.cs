using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lucene.Net.Documents;
using Lucene.Net.Index;
using Lucene.Net.Search;
using Lucene.Net.Store;
using Lucene.Net.Util;

namespace Cinder.Search;

/// <summary>
/// Lucene.NET-backed full-text index for a single case. Adding a file again replaces it.
///
/// <para>One file is a handful of index documents:</para>
/// <list type="bullet">
/// <item><b>Parts</b> hold what is searched: the file's words with its name, path, tags, user and
/// source. A file is one part unless its text is longer than <see cref="PartChars"/>, because
/// the words of one document have to fit in memory while it is being added.</item>
/// <item><b>Passages</b> hold the text itself, a few thousand characters each, so a result can
/// show the lines around the match without the evidence being read again.</item>
/// </list>
/// Everything is analysed by <see cref="EvidenceAnalyzer"/>; <see cref="SearchQuery"/> turns what
/// the examiner typed into a query.
/// </summary>
public sealed class CaseIndex : IDisposable
{
    internal const LuceneVersion Version = LuceneVersion.LUCENE_48;

    /// <summary>
    /// Raised whenever old indexes would answer differently from new ones. An index of another
    /// format is refused: half-understood, it would answer "no results" for words it holds.
    /// </summary>
    private const string Format = "2";
    private const string FormatKey = "cinder.format";
    private const string CoverageKey = "cinder.coverage";

    /// <summary>Longest text, in characters, searched as one document.</summary>
    internal int PartChars { get; init; } = 32 << 20;

    /// <summary>Text repeated at the start of the next part or passage, so a phrase across the cut is found.</summary>
    private const int Overlap = 256;
    private const int PassageChars = 4096;

    private readonly FSDirectory _dir;
    private readonly EvidenceAnalyzer _analyzer = new();
    private readonly Dictionary<string, string> _coverage = [];
    private readonly System.Threading.Lock _readerLock = new();
    private IndexWriter? _writer;
    private DirectoryReader? _reader;

    /// <exception cref="SearchIndexFormatException">The folder holds an index this version cannot use.</exception>
    public CaseIndex(string path)
    {
        System.IO.Directory.CreateDirectory(path);
        _dir = FSDirectory.Open(path);
        try
        {
            if (DirectoryReader.IndexExists(_dir))
            {
                using var reader = DirectoryReader.Open(_dir);
                var data = reader.IndexCommit.UserData;
                if (!data.TryGetValue(FormatKey, out var format) || format != Format)
                {
                    throw new SearchIndexFormatException(
                        "it was built by another version of Cinder or another program, and would miss words that are in it. Index the folder again into an empty folder.");
                }
                if (data.TryGetValue(CoverageKey, out var coverage))
                {
                    _coverage = JsonSerializer.Deserialize<Dictionary<string, string>>(coverage) ?? [];
                }
            }
        }
        catch
        {
            _dir.Dispose();
            _analyzer.Dispose();
            throw;
        }
    }

    /// <summary>True when <paramref name="path"/> already holds an index (as opposed to any other folder).</summary>
    public static bool Exists(string path)
    {
        if (!System.IO.Directory.Exists(path))
        {
            return false;
        }
        using var dir = FSDirectory.Open(path);
        return DirectoryReader.IndexExists(dir);
    }

    /// <summary>
    /// What the index does not hold, one line per folder that was indexed with gaps, or null. It
    /// is kept in the index, because "no results" next month needs the same warning as today.
    /// </summary>
    public string? Coverage
    {
        get
        {
            lock (_readerLock)
            {
                return _coverage.Count == 0 ? null : string.Join("\n", _coverage.Select(kv => $"{kv.Key}: {kv.Value}"));
            }
        }
    }

    /// <summary>Records (or, with null, clears) what a run over <paramref name="source"/> left out. Saved by <see cref="Commit"/>.</summary>
    public void SetCoverage(string source, string? gaps)
    {
        lock (_readerLock)
        {
            if (gaps is null)
            {
                _coverage.Remove(source);
            }
            else
            {
                _coverage[source] = gaps;
            }
        }
    }

    /// <summary>Files currently searchable. Zero for a folder that has never been indexed into.</summary>
    public int DocumentCount => WithReader(0, searcher =>
    {
        var counter = new TotalHitCountCollector();
        searcher.Search(new TermQuery(new Term("kind", "file")), counter);
        return counter.TotalHits;
    });

    public void OpenForWrite()
    {
        // Idempotent: a second writer on the same directory fails on the write lock, which
        // made every "index another folder" after the first one throw.
        if (_writer is not null)
        {
            return;
        }
        var config = new IndexWriterConfig(Version, _analyzer)
        {
            OpenMode = OpenMode.CREATE_OR_APPEND,
            RAMBufferSizeMB = 64,
        };
        _writer = new IndexWriter(_dir, config);
        Commit();       // marks the format, so a run that is killed leaves an index that opens
    }

    /// <summary>Adds a document whose text is at hand.</summary>
    public void IndexDocument(IndexableDoc doc)
    {
        ArgumentNullException.ThrowIfNull(doc);
        IndexDocument(doc, new StringReader(doc.Text ?? ""));
    }

    /// <summary>
    /// Adds a document, reading its text from <paramref name="text"/> (instead of
    /// <see cref="IndexableDoc.Text"/>) to the end, however long it is.
    /// </summary>
    public void IndexDocument(IndexableDoc doc, TextReader text, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(text);
        if (_writer is null)
        {
            throw new InvalidOperationException("Call OpenForWrite() before indexing.");
        }

        // An index term holds at most 32,766 bytes, and a path can be longer.
        var key = doc.Id.Length <= 4096 ? doc.Id : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(doc.Id)));

        // Replace rather than add: indexing the same source twice must not double its hits.
        _writer.DeleteDocuments(new Term("file", key));

        // Passages wait until their part is added: the writer reads the part through the same
        // per-thread token stream that adding a passage would use.
        var passages = new List<string>();
        var input = new PartReader(text, passages.Add, ct);
        try
        {
            var first = true;
            do
            {
                input.StartPart(PartChars);
                _writer.AddDocument(Part(doc, key, first ? "file" : "part", input));
                first = false;
                if (!input.HasMore)
                {
                    input.FinishPassages();
                }
                foreach (var passage in passages)
                {
                    _writer.AddDocument(new Document
                    {
                        new StringField("file", key, Field.Store.NO),
                        new TextField("passage", passage, Field.Store.YES),
                    });
                }
                passages.Clear();
            }
            while (input.HasMore);
        }
        catch
        {
            // Half a file would be found by some of its words and not by others.
            _writer.DeleteDocuments(new Term("file", key));
            throw;
        }
    }

    private static Document Part(IndexableDoc doc, string key, string kind, TextReader text)
    {
        var d = new Document
        {
            new StringField("file", key, Field.Store.YES),
            new StringField("kind", kind, Field.Store.NO),
            new StoredField("id", doc.Id),
            new TextField("source", doc.Source, Field.Store.YES),
            new TextField("user", doc.User ?? "", Field.Store.YES),
            new TextField("path", doc.Path ?? "", Field.Store.YES),
            new TextField("summary", doc.Summary ?? "", Field.Store.YES),
            new TextField("tags", string.Join(" ", doc.Tags ?? []), Field.Store.YES),
            new TextField("text", text),
        };
        if (doc.Timestamp is { } ts)
        {
            d.Add(new Int64Field("timestamp", ts.ToUnixTimeMilliseconds(), Field.Store.YES));
        }
        return d;
    }

    public void Commit()
    {
        if (_writer is null)
        {
            return;
        }
        string coverage;
        lock (_readerLock)
        {
            coverage = JsonSerializer.Serialize(_coverage);
        }
        _writer.SetCommitData(new Dictionary<string, string> { [FormatKey] = Format, [CoverageKey] = coverage });
        _writer.Commit();
    }

    /// <summary>The best <paramref name="max"/> files for a query. See <see cref="Find"/>.</summary>
    public IReadOnlyList<SearchHit> Search(string query, int max = 100, bool syntax = false) => Find(query, max, syntax).Hits;

    /// <summary>
    /// Finds files. Normally <paramref name="query"/> is taken as it is written: a file must
    /// contain every word, a word with punctuation in it (an address, a path, a time) is found
    /// as a sequence, "quotes" make a phrase, OR gives a choice and * stands for any ending.
    /// With <paramref name="syntax"/> it is a Lucene query instead.
    /// </summary>
    /// <exception cref="FormatException">
    /// The query cannot be understood. "No hits" for a typo would tell the examiner the evidence
    /// contains nothing when the search never ran.
    /// </exception>
    public SearchResults Find(string query, int max = 100, bool syntax = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(max);
        var parsed = SearchQuery.Parse(query, syntax, _analyzer);

        return WithReader(new SearchResults([], false), searcher =>
        {
            try
            {
                // A long file has several parts and is one result. Its parts are read off in
                // order of score, so the first one seen is its best.
                var hits = new List<SearchHit>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                ScoreDoc? after = null;

                // Worked out once: finding the words a * stands for means reading the word list.
                var words = parsed.Passages is null ? null : searcher.Rewrite(parsed.Passages);
                var terms = new HashSet<Term>();
                words?.ExtractTerms(terms);
                var wanted = terms.Select(t => t.Text).ToHashSet(StringComparer.Ordinal);
                var more = false;
                while (!more)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = searcher.SearchAfter(after, parsed.Files, FilesOnly, max + 1).ScoreDocs;
                    foreach (var sd in page)
                    {
                        var d = searcher.Doc(sd.Doc);
                        if (!seen.Add(d.Get("file")))
                        {
                            continue;
                        }
                        if (hits.Count >= max)
                        {
                            more = true;
                            break;
                        }
                        hits.Add(new SearchHit(
                            Id: d.Get("id"),
                            Source: d.Get("source"),
                            User: d.Get("user"),
                            Path: d.Get("path"),
                            Summary: d.Get("summary"),
                            Score: sd.Score,
                            Timestamp: d.GetField("timestamp")?.GetInt64Value() is { } ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null)
                        {
                            Snippet = Snippet(searcher, words, wanted, d.Get("file")),
                        });
                    }
                    if (page.Length < max + 1)
                    {
                        break;
                    }
                    after = page[^1];
                }
                return new SearchResults(hits, more);
            }
            catch (BooleanQuery.TooManyClausesException)
            {
                throw new FormatException("the * stands for too many different words. Give more of the word.");
            }
        });
    }

    /// <summary>Leaves the passages out, which a query such as <c>*:*</c> would also match.</summary>
    private static readonly Filter FilesOnly = new QueryWrapperFilter(new BooleanQuery
    {
        { new TermQuery(new Term("kind", "file")), Occur.SHOULD },
        { new TermQuery(new Term("kind", "part")), Occur.SHOULD },
    });

    /// <summary>The text around the best match in a file, or null when the match is in its name or path.</summary>
    private string? Snippet(IndexSearcher searcher, Query? words, HashSet<string> wanted, string key)
    {
        if (words is null)
        {
            return null;
        }
        var best = searcher.Search(words, new QueryWrapperFilter(new TermQuery(new Term("file", key))), 1).ScoreDocs;
        if (best.Length == 0)
        {
            return null;
        }
        var text = searcher.Doc(best[0].Doc).Get("passage");

        // The spot where the most of the wanted words stand close together.
        var found = _analyzer.Words(text).Where(w => wanted.Contains(w.Word)).ToList();
        const int Close = 80;
        var (at, most) = (0, 0);
        for (var i = 0; i < found.Count; i++)
        {
            var together = found.Skip(i).TakeWhile(w => w.Start - found[i].Start <= Close).Select(w => w.Word).Distinct().Count();
            if (together > most)
            {
                (at, most) = (found[i].Start, together);
            }
        }
        const int Before = 60, Length = 220;
        var from = Math.Max(0, at - Before);
        while (from > 0 && from < at && !char.IsWhiteSpace(text[from - 1]))
        {
            from++;
        }
        var to = Math.Min(text.Length, from + Length);
        var cut = string.Join(' ', text[from..to].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return (from > 0 ? "..." : "") + cut + (to < text.Length ? "..." : "");
    }

    /// <summary>
    /// Runs <paramref name="use"/> on the current contents, or returns <paramref name="empty"/>
    /// when nothing was ever indexed. The reader is held open while in use, so files can be
    /// added on another thread meanwhile.
    /// </summary>
    private T WithReader<T>(T empty, Func<IndexSearcher, T> use)
    {
        DirectoryReader reader;
        lock (_readerLock)
        {
            if (_writer is null && _reader is null && !DirectoryReader.IndexExists(_dir))
            {
                return empty;
            }
            if (_reader is null)
            {
                _reader = _writer is null ? DirectoryReader.Open(_dir) : DirectoryReader.Open(_writer, applyAllDeletes: true);
            }
            else if (_writer is not null && DirectoryReader.OpenIfChanged(_reader, _writer, applyAllDeletes: true) is { } refreshed)
            {
                _reader.DecRef();
                _reader = refreshed;
            }
            reader = _reader;
            reader.IncRef();
        }
        try
        {
            return use(new IndexSearcher(reader));
        }
        finally
        {
            reader.DecRef();
        }
    }

    public void Dispose()
    {
        _writer?.Dispose();
        lock (_readerLock)
        {
            _reader?.DecRef();
            _reader = null;
        }
        _analyzer.Dispose();
        _dir.Dispose();
    }

    /// <summary>
    /// Hands one long text out as parts, repeating the end of each at the start of the next, and
    /// passes everything that goes by to <c>passage</c> in short overlapping pieces.
    /// </summary>
    private sealed class PartReader(TextReader inner, Action<string> passage, CancellationToken ct) : TextReader
    {
        private readonly StringBuilder _passage = new();
        private readonly char[] _peeked = new char[1];
        private string _tail = "";
        private int _repeatAt;
        private long _left;
        private bool _hasPeeked, _ended, _new;

        /// <summary>True when the last part ended before the text did.</summary>
        public bool HasMore
        {
            get
            {
                if (!_ended && !_hasPeeked)
                {
                    _hasPeeked = inner.Read(_peeked, 0, 1) > 0;
                    _ended = !_hasPeeked;
                }
                return !_ended;
            }
        }

        public void StartPart(int chars)
        {
            _left = chars;
            _repeatAt = 0;
        }

        public override int Read(char[] buffer, int index, int count)
        {
            ct.ThrowIfCancellationRequested();
            if (_repeatAt < _tail.Length)
            {
                var again = Math.Min(count, _tail.Length - _repeatAt);
                _tail.CopyTo(_repeatAt, buffer, index, again);
                _repeatAt += again;
                return again;
            }
            if (_left <= 0 || !HasMore)
            {
                return 0;
            }
            buffer[index] = _peeked[0];
            _hasPeeked = false;
            var n = 1 + Math.Max(0, inner.Read(buffer, index + 1, (int)Math.Min(count - 1, _left - 1)));
            _left -= n;
            Pass(buffer.AsSpan(index, n));
            if (_left <= 0)
            {
                _tail = _passage.Length <= Overlap ? _passage.ToString() : _passage.ToString(_passage.Length - Overlap, Overlap);
                _repeatAt = _tail.Length;   // not again in this part; StartPart rewinds it
            }
            return n;
        }

        private void Pass(ReadOnlySpan<char> text)
        {
            while (text.Length > 0)
            {
                var take = Math.Min(text.Length, PassageChars - _passage.Length);
                _passage.Append(text[..take]);
                _new = true;
                text = text[take..];
                if (_passage.Length >= PassageChars)
                {
                    passage(_passage.ToString());
                    _passage.Remove(0, PassageChars - Overlap);
                    _new = false;
                }
            }
        }

        public void FinishPassages()
        {
            if (_new)
            {
                passage(_passage.ToString());
                _new = false;
            }
        }
    }
}

/// <summary>An index folder that this version of Cinder cannot search correctly.</summary>
public sealed class SearchIndexFormatException(string message) : IOException(message);

public sealed record IndexableDoc(
    string Id,
    string Source,
    string? User,
    string? Path,
    string? Summary,
    string? Text,
    DateTimeOffset? Timestamp,
    IReadOnlyList<string>? Tags = null);

/// <param name="Hits">Best first, one per file.</param>
/// <param name="More">True when more files match than were asked for.</param>
public sealed record SearchResults(IReadOnlyList<SearchHit> Hits, bool More);

public sealed record SearchHit(
    string Id,
    string Source,
    string? User,
    string? Path,
    string? Summary,
    double Score,
    DateTimeOffset? Timestamp)
{
    /// <summary>The text around the match, or null when only the name or path matched.</summary>
    public string? Snippet { get; init; }
}
