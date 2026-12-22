using System.Web;
using Cinder.App.Services;
using Cinder.App.ViewModels.Tools;
using FluentAssertions;
using Xunit;

namespace Cinder.App.Tests;

public sealed class CloudPullToolTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("cinder-cloud-tool").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private CloudPullTool Tool(params string[] providers)
    {
        var store = new SettingsStore(Path.Combine(_root, "settings.json"));
        store.Save(new CinderSettings { CloudClientIds = providers.ToDictionary(p => p, p => "id-" + p) });
        return new CloudPullTool(store);
    }

    [Theory]
    [InlineData("google-drive", "https://www.googleapis.com/auth/drive.metadata.readonly https://www.googleapis.com/auth/drive.activity.readonly")]
    [InlineData("onedrive", "Files.Read.All Sites.Read.All offline_access")]
    [InlineData("dropbox", "files.metadata.read")]
    public void The_link_shown_is_the_connectors_with_its_scope_and_a_one_time_state(string provider, string scope)
    {
        var tool = Tool("google-drive", "onedrive", "dropbox");
        tool.Provider = provider;
        var first = HttpUtility.ParseQueryString(new Uri(tool.AuthorizeUrl!).Query);

        first["scope"].Should().Be(scope, "no wider access than the connector uses");
        first["state"].Should().NotBeNullOrEmpty();
        first["client_id"].Should().Be("id-" + provider);
        first["redirect_uri"].Should().Be(tool.RedirectUri);

        tool.ConnectCommand.Execute(null);
        HttpUtility.ParseQueryString(new Uri(tool.AuthorizeUrl!).Query)["state"].Should().NotBe(first["state"]);
    }

    [Fact]
    public void Without_a_client_id_there_is_no_link()
    {
        var tool = Tool("dropbox");

        tool.AuthorizeUrl.Should().BeNull();
        tool.Instructions.Should().Contain("client ID");
    }
}
