using System.Text;
using Cinder.Search;
using FluentAssertions;
using Xunit;

namespace Cinder.Core.Tests;

/// <summary>What an examiner types has to find the text it is in, or say that it did not run.</summary>
public sealed class SearchTermsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cinder-terms-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // Lucene can hold a handle briefly on Windows; a leftover temp folder is harmless.
        }
    }

    private static IndexableDoc Doc(string id, string? text) =>
        new(Id: id, Source: "file", User: null, Path: id, Summary: id.Split('\\', '/')[^1], Text: text, Timestamp: null);

    private CaseIndex Index(params (string Id, string Text)[] docs)
    {
        var index = new CaseIndex(_dir);
        index.OpenForWrite();
        foreach (var (id, text) in docs)
        {
            index.IndexDocument(Doc(id, text));
        }
        index.Commit();
        return index;
    }

    [Theory]
    [InlineData("evil.com")]
    [InlineData("mail.evil.com")]
    [InlineData("https://mail.evil.com/login")]
    [InlineData("report")]
    [InlineData("report.docx")]
    [InlineData("quarterly_Report.docx")]
    [InlineData("example")]
    [InlineData("alice@example.com")]
    [InlineData(@"C:\Users\bob")]
    [InlineData("10:30")]
    [InlineData("the")]
    [InlineData("*evil.com")]
    [InlineData("quart*")]
    [InlineData("quart*.docx")]
    [InlineData("\"login at 10:30\"")]
    [InlineData("alice OR nobody")]
    [InlineData("alice AND evil.com")]
    [InlineData("(login)")]
    [InlineData("東京")]
    [InlineData("müller")]
    public void A_query_is_found_as_it_is_written(string query)
    {
        using var index = Index((@"C:\Users\bob\quarterly_Report.docx",
            "the https://mail.evil.com/login at 10:30 by alice@example.com for Müller in 東京都"));

        index.Search(query).Should().ContainSingle();
    }

    [Theory]
    [InlineData("alice@example.com", "bob@example.com writes to alice@other.org")]
    [InlineData("evil.com", "evil plans, com port")]
    [InlineData("red car", "a red bicycle")]
    [InlineData("\"red car\"", "the car is red")]
    [InlineData("東京", "京東")]
    public void Every_word_has_to_be_there_and_in_order_where_it_is_one_piece(string query, string text)
    {
        using var index = Index(("a", text));

        index.Search(query).Should().BeEmpty();
    }

    [Theory]
    [InlineData("...")]
    [InlineData("*")]
    [InlineData("\"\"")]
    public void A_query_with_nothing_to_look_for_is_an_error(string query)
    {
        using var index = Index(("a", "text"));

        index.Invoking(i => i.Search(query)).Should().Throw<FormatException>();
    }

    [Fact]
    public void Lucene_syntax_refuses_a_field_that_does_not_exist()
    {
        using var index = Index((@"C:\x\report.txt", "nothing here"));

        index.Search("path:report", syntax: true).Should().ContainSingle();
        index.Invoking(i => i.Search("filename:report", syntax: true)).Should().Throw<FormatException>().WithMessage("*no field \"filename\"*");
        index.Invoking(i => i.Search("passage:nothing", syntax: true)).Should().Throw<FormatException>();
    }

    [Fact]
    public void Lucene_syntax_answers_a_query_that_only_excludes()
    {
        using var index = Index(("a.txt", "red"), ("b.txt", "blue"));

        index.Search("NOT red", syntax: true).Should().ContainSingle().Which.Id.Should().Be("b.txt");
        index.Search("*:*", syntax: true).Should().HaveCount(2, "the stored passages are not files");
    }

    [Fact]
    public void A_hit_shows_the_text_around_the_match_wherever_it_is_in_the_file()
    {
        var filler = string.Concat(Enumerable.Repeat("lorem ipsum dolor ", 5_000));
        using var index = Index(("a.txt", filler + "the money is in locker seventeen tonight " + filler));

        var hit = index.Search("locker seventeen").Should().ContainSingle().Subject;

        hit.Snippet.Should().Contain("money is in locker seventeen tonight");
        hit.Snippet!.Length.Should().BeLessThan(300);
        index.Search("a.txt").Should().ContainSingle().Which.Snippet.Should().BeNull("only the name matches");
    }

    [Fact]
    public void A_text_longer_than_one_part_is_one_file_and_has_no_seams()
    {
        // Every word is its own number, so any phrase across a seam that got lost would show.
        var text = string.Join(' ', Enumerable.Range(1000, 6000));
        using var index = new CaseIndex(_dir) { PartChars = 5000 };
        index.OpenForWrite();
        index.IndexDocument(Doc("long.txt", text));
        index.Commit();

        index.DocumentCount.Should().Be(1);
        for (var n = 1000; n < 6990; n += 7)
        {
            var phrase = $"\"{n} {n + 1} {n + 2}\"";
            var hit = index.Search(phrase).Should().ContainSingle(phrase).Subject;
            hit.Snippet.Should().Contain($"{n} {n + 1} {n + 2}");
        }
    }

    [Fact]
    public void Indexing_a_long_file_again_leaves_nothing_of_the_old_text()
    {
        using var index = new CaseIndex(_dir) { PartChars = 100 };
        index.OpenForWrite();
        index.IndexDocument(Doc("a.txt", string.Concat(Enumerable.Repeat("old words ", 200))));
        index.IndexDocument(Doc("a.txt", "new"));
        index.Commit();

        index.Search("old").Should().BeEmpty();
        index.Search("new").Should().ContainSingle();
        index.DocumentCount.Should().Be(1);
    }

    [Fact]
    public void Very_long_names_paths_and_words_are_searchable()
    {
        var path = @"C:\" + string.Concat(Enumerable.Repeat(@"folder\", 6000)) + "end.txt";
        using var index = Index((path, new string('A', 100_000) + " " + new string('B', 400) + " tail"));

        index.Search("end.txt").Should().ContainSingle();
        index.Search("tail").Should().ContainSingle();
        index.Search(new string('b', 400)).Should().ContainSingle("a long word is cut the same way in the query and the file");
    }

    [Fact]
    public void More_files_than_asked_for_is_said_and_exactly_as_many_is_not()
    {
        using var index = Index([.. Enumerable.Range(0, 5).Select(i => ($"{i}.txt", "same"))]);

        index.Find("same", 4).More.Should().BeTrue();
        index.Find("same", 4).Hits.Should().HaveCount(4);
        index.Find("same", 5).More.Should().BeFalse();
    }

    [Fact]
    public void Coverage_is_kept_in_the_index()
    {
        using (var index = Index(("a", "x")))
        {
            index.SetCoverage("C:\\case", "2 files could not be read.");
            index.Commit();
        }
        using (var again = new CaseIndex(_dir))
        {
            again.Coverage.Should().Be("C:\\case: 2 files could not be read.");
            again.OpenForWrite();
            again.SetCoverage("C:\\case", null);
            again.Commit();
        }
        using var clean = new CaseIndex(_dir);
        clean.Coverage.Should().BeNull();
    }

    [Fact]
    public void An_index_of_another_format_is_refused_and_left_alone()
    {
        using (var dir = Lucene.Net.Store.FSDirectory.Open(_dir))
        using (var analyzer = new Lucene.Net.Analysis.Standard.StandardAnalyzer(Lucene.Net.Util.LuceneVersion.LUCENE_48))
        using (var writer = new Lucene.Net.Index.IndexWriter(dir, new Lucene.Net.Index.IndexWriterConfig(Lucene.Net.Util.LuceneVersion.LUCENE_48, analyzer)))
        {
            writer.AddDocument([new Lucene.Net.Documents.TextField("text", "old", Lucene.Net.Documents.Field.Store.NO)]);
        }
        var before = Directory.GetFiles(_dir).Order().ToList();

        FluentActions.Invoking(() => new CaseIndex(_dir)).Should().Throw<SearchIndexFormatException>();
        Directory.GetFiles(_dir).Order().Should().Equal(before);
    }

    [Fact]
    public async Task Searching_while_files_are_added_works()
    {
        using var index = Index(("first", "needle"));
        var add = Task.Run(() =>
        {
            for (var i = 0; i < 400; i++)
            {
                index.IndexDocument(Doc("n" + i, "needle hay"));
                if (i % 50 == 0) index.Commit();
            }
        });
        while (!add.IsCompleted)
        {
            index.Search("needle", 10).Should().NotBeEmpty();
        }
        await add;
        index.Search("needle", 1000).Should().HaveCount(401);
    }

    [Fact]
    public void Readable_text_finds_the_three_ways_programs_store_it_at_any_position()
    {
        var bytes = new List<byte> { 1, 2, 3 };
        bytes.AddRange(Encoding.ASCII.GetBytes("ascii words"));
        bytes.AddRange([0, 0, 0, 0xFF]);
        bytes.AddRange(Encoding.Unicode.GetBytes("wide Größe"));
        bytes.AddRange([0, 0, 0xFF, 0xFE, 0x01]);
        bytes.AddRange(Encoding.Unicode.GetBytes("Привет"));
        bytes.AddRange([0, 0, 0xFF]);
        bytes.AddRange(Encoding.UTF8.GetBytes("naïve 東京"));
        bytes.Add(0);
        foreach (var shift in new[] { 0, 1 })
        {
            using var text = new ReadableText(new MemoryStream([.. new byte[shift], .. bytes]));
            var all = text.ReadToEnd();
            all.Should().Contain("ascii words").And.Contain("wide Größe").And.Contain("Привет").And.Contain("naïve 東京");
        }
    }

    [Fact]
    public void Readable_text_takes_any_bytes()
    {
        var bytes = new byte[4 << 20];
        new Random(1).NextBytes(bytes);
        byte[] pastTheEnd = [0xF4, 0x90, 0x80, 0x80, 0xED, 0xA0, 0x80, 0xE0, 0x80, 0x80, 0xF4];

        using var text = new ReadableText(new MemoryStream([.. pastTheEnd, .. bytes, .. pastTheEnd, .. "tail end"u8]));

        text.ReadToEnd().Should().EndWith("tail end\n");
    }

    [Fact]
    public void Readable_text_does_not_cut_words_in_a_long_run()
    {
        var words = string.Join(' ', Enumerable.Range(100_000, 40_000));
        using var text = new ReadableText(new MemoryStream(Encoding.ASCII.GetBytes("\0" + words)));

        text.ReadToEnd().Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Should().Equal(words.Split(' '));
    }
}
