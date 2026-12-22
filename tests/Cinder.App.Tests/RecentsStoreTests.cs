using Cinder.App.Services;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

public sealed class RecentsStoreTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-recents-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Theory]
    [InlineData("""{"Cases": null, "Evidence": null}""")]
    [InlineData("""{"Cases": [null, {"Name": null}], "Evidence": [null, {"Path": null}]}""")]
    [InlineData("null")]
    [InlineData("{ not json")]
    public void A_damaged_list_of_recent_items_is_an_empty_one_not_a_crash(string content)
    {
        var path = Path.Combine(_dir, "recents.json");
        File.WriteAllText(path, content);

        var read = new RecentsStore(path).Load();

        read.Cases.Should().BeEmpty();
        read.Evidence.Should().BeEmpty();
    }
}
