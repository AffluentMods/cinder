using System.IO.Compression;
using System.Net;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Custody;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

[Collection(ActiveCaseCollection.Name)]
public sealed class GalleryAndLookupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-gallery-").FullName;

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(_dir, recursive: true);
    }

    /// <summary>A valid one-bit PNG of nothing but black, which packs into almost no space.</summary>
    private static byte[] BlackPng(int width, int height)
    {
        using var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        void Chunk(string type, byte[] data)
        {
            byte[] body = [.. System.Text.Encoding.ASCII.GetBytes(type), .. data];
            png.Write(BigEndian(data.Length));
            png.Write(body);
            png.Write(BigEndian((int)Crc(body)));
        }
        Chunk("IHDR", [.. BigEndian(width), .. BigEndian(height), 1, 0, 0, 0, 0]);
        using (var packed = new MemoryStream())
        {
            using (var z = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                var row = new byte[(width + 7) / 8 + 1];
                for (var y = 0; y < height; y++) z.Write(row);
            }
            Chunk("IDAT", packed.ToArray());
        }
        Chunk("IEND", []);
        return png.ToArray();

        static byte[] BigEndian(int n) => [(byte)(n >> 24), (byte)(n >> 16), (byte)(n >> 8), (byte)n];
        static uint Crc(byte[] data)
        {
            var crc = 0xFFFFFFFFu;
            foreach (var b in data)
            {
                crc ^= b;
                for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
            return ~crc;
        }
    }

    [Fact]
    public void A_small_file_that_declares_an_enormous_picture_is_refused_before_it_is_decoded()
    {
        var hostile = BlackPng(20_000, 20_000);
        hostile.Length.Should().BeLessThan(2_000_000, "that is the point: the file is small and 1.6 GB once drawn");

        var act = () => GalleryTool.ThrowIfTooLargeToDraw(new MemoryStream(hostile));
        act.Should().Throw<InvalidDataException>().WithMessage("*20,000 by 20,000*");

        using var ordinary = new MemoryStream(BlackPng(64, 48));
        GalleryTool.ThrowIfTooLargeToDraw(ordinary);
        ordinary.Position.Should().Be(0, "the picture is decoded from the same stream next");
        GalleryTool.ThrowIfTooLargeToDraw(new MemoryStream("not a picture"u8.ToArray()));
    }

    [Fact]
    public async Task Opening_a_folder_of_pictures_is_recorded_in_the_case()
    {
        var session = await TestCases.NewAsync(_dir, "alpha");
        ActiveCaseContext.Set(session);
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "pics")).FullName;
        File.WriteAllBytes(Path.Combine(folder, "a.png"), BlackPng(8, 8));
        var tool = new GalleryTool();

        await tool.LoadAsync(folder, CancellationToken.None);

        tool.Items.Should().ContainSingle();
        (await TestCases.DetailsAsync(session, CustodyAction.ParserRan)).Should().ContainSingle()
            .Which.GetProperty("Rows").GetInt32().Should().Be(1);
    }

    // ---------------------------------------------------------------- VirusTotal

    private sealed class Answer(Func<HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Requests { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(respond());
        }
    }

    [Fact]
    public async Task Every_hash_that_was_sent_is_recorded_whatever_the_answer_was()
    {
        var session = await TestCases.NewAsync(_dir, "alpha");
        ActiveCaseContext.Set(session);
        const string Hash = "44d88612fea8a8f36de82e1278abb02f";
        (Func<HttpResponseMessage> Respond, string Outcome)[] answers =
        [
            (() => new HttpResponseMessage(HttpStatusCode.NotFound), "no record"),
            (() => new HttpResponseMessage(HttpStatusCode.TooManyRequests), "quota used up"),
            (() => new HttpResponseMessage(HttpStatusCode.Unauthorized), "key rejected"),
            (() => throw new HttpRequestException("no route to host"), "failed"),
            (() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"attributes":{"last_analysis_stats":{"malicious":3,"undetected":7}}}}""",
                    System.Text.Encoding.UTF8, "application/json"),
            }, "found"),
        ];
        foreach (var (respond, _) in answers)
        {
            var tool = new VirusTotalTool(new HttpClient(new Answer(respond))) { ApiKey = "test-key", Hash = Hash };
            await tool.LookupCommand.ExecuteAsync(null);
            tool.StatusLine.Should().EndWith("recorded in the custody log.");
        }

        var entries = await TestCases.DetailsAsync(session, CustodyAction.Annotation);
        entries.Select(e => e.GetProperty("Outcome").GetString()).Should().Equal(answers.Select(a => a.Outcome));
        entries.Should().OnlyContain(e => e.GetProperty("Hash").GetString() == Hash);
        entries.Should().OnlyContain(e => !e.GetRawText().Contains("test-key"));

        // Nothing leaves the machine for something that is not a hash, so nothing is recorded.
        var refused = new Answer(() => new HttpResponseMessage(HttpStatusCode.NotFound));
        await new VirusTotalTool(new HttpClient(refused)) { ApiKey = "test-key", Hash = "report.docx" }.LookupCommand.ExecuteAsync(null);
        refused.Requests.Should().Be(0);
        (await TestCases.DetailsAsync(session, CustodyAction.Annotation)).Should().HaveCount(answers.Length);
    }
}
