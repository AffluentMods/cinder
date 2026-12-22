using System.Text.Json;
using Cinder.App.Services;
using Cinder.App.ViewModels;
using Cinder.App.ViewModels.Tools;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Workflow;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cinder.App.Tests;

/// <summary>
/// A workflow file comes from somebody else. Opening and running one must show what it reads and
/// writes, keep it inside the folder the examiner picked, and never replace a file.
/// </summary>
[Collection(ActiveCaseCollection.Name)]
public sealed class WorkflowSafetyTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("cinder-workflow").FullName;
    private readonly string _out;

    public WorkflowSafetyTests()
    {
        _out = Directory.CreateDirectory(Path.Combine(_dir, "out")).FullName;
        ActiveCaseContext.Set(null);
    }

    public void Dispose()
    {
        ActiveCaseContext.Set(null);
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Save(params WorkflowNode[] nodes)
    {
        var edges = nodes.Zip(nodes.Skip(1), (a, b) => new WorkflowEdge { From = a.Id, To = b.Id }).ToList();
        var path = Path.Combine(_dir, "wf.json");
        File.WriteAllText(path, new Cinder.Workflow.Workflow { Name = "t", Nodes = [.. nodes], Edges = edges }.ToJson());
        return path;
    }

    private static WorkflowNode Node(string id, string kind, string? path = null, string parameter = "path")
    {
        var node = new WorkflowNode { Id = id, Kind = kind };
        if (path is not null)
        {
            node.Parameters[parameter] = JsonSerializer.SerializeToElement(path);
        }
        return node;
    }

    private string Evidence()
    {
        var path = Path.Combine(_dir, "evidence.bin");
        File.WriteAllText(path, "abc");
        return path;
    }

    [Theory]
    [InlineData("report", "path")]
    [InlineData("index", "path")]
    [InlineData("carve", "output")]
    public async Task A_step_that_writes_outside_the_picked_folder_is_refused_and_nothing_runs_Async(string kind, string parameter)
    {
        var victim = Path.Combine(_dir, "victim");
        await File.WriteAllTextAsync(victim, "keep me");
        var tool = new WorkflowsTool { OutputFolder = _out };
        await tool.LoadFileAsync(Save(Node("first", "hash", Evidence()), Node("w", kind, victim, parameter)), default);

        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().Contain("outside the output folder").And.Contain("\"w\"");
        (await File.ReadAllTextAsync(victim)).Should().Be("keep me");
        Directory.EnumerateFileSystemEntries(_out).Should().BeEmpty();
        tool.Outputs.Should().BeEmpty();
    }

    [Theory]
    [InlineData("../escape.md")]
    [InlineData("sub/../../escape.md")]
    [InlineData(".")]
    public void Dots_do_not_lead_out_of_the_folder(string path)
    {
        var workflow = new Cinder.Workflow.Workflow { Nodes = [Node("r", "report", path)] };
        var act = () => WorkflowPlan.Create(workflow, _dir, _out);
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*outside the output folder*");
    }

    [Fact]
    public async Task Every_path_is_shown_before_anything_runs_Async()
    {
        var evidence = Evidence();
        var tool = new WorkflowsTool();
        await tool.LoadFileAsync(Save(Node("h", "hash", "evidence.bin"), Node("r", "report", "notes/summary.md")), default);

        tool.WritesFiles.Should().BeTrue();
        tool.Nodes[1].Writes.Should().Contain("Choose an output folder").And.Contain("notes/summary.md");
        await tool.RunCommand.ExecuteAsync(null);
        tool.StatusLine.Should().Contain("Choose an output folder");

        tool.OutputFolder = _out;

        tool.Nodes[0].Reads.Should().Be(evidence, "a relative input is looked up next to the workflow file");
        tool.Nodes[1].Writes.Should().Be(Path.Combine(_out, "notes", "summary.md"));
        await tool.RunCommand.ExecuteAsync(null);
        tool.StatusLine.Should().StartWith("Finished: 2 steps");
        File.Exists(Path.Combine(_out, "notes", "summary.md")).Should().BeTrue();
    }

    [Fact]
    public async Task A_second_run_does_not_write_over_the_first_result_Async()
    {
        var tool = new WorkflowsTool { OutputFolder = _out };
        await tool.LoadFileAsync(Save(Node("h", "hash", Evidence()), Node("r", "report", "summary.md")), default);
        await tool.RunCommand.ExecuteAsync(null);
        var first = await File.ReadAllTextAsync(Path.Combine(_out, "summary.md"));

        await tool.RunCommand.ExecuteAsync(null);

        tool.StatusLine.Should().Contain("already exists");
        (await File.ReadAllTextAsync(Path.Combine(_out, "summary.md"))).Should().Be(first);
    }

    [Fact]
    public async Task The_report_step_itself_refuses_to_replace_a_file_Async()
    {
        var existing = Path.Combine(_out, "r.md");
        await File.WriteAllTextAsync(existing, "earlier");
        var act = () => WorkflowHandlers.BuildRunner(_ => { })
            .RunAsync(new Cinder.Workflow.Workflow { Nodes = [Node("r", "report", existing)] });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*already exists*");
        (await File.ReadAllTextAsync(existing)).Should().Be("earlier");
    }

    [Theory]
    [InlineData("ok\n\n## hash\n\nverified")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u2028b")]
    public void An_id_with_a_line_break_or_hidden_character_is_rejected(string id)
    {
        var act = () => new Cinder.Workflow.Workflow { Nodes = [Node(id, "hash")] }.TopologicalOrder();
        act.Should().Throw<WorkflowDefinitionException>().WithMessage("*hidden character*");
    }

    [Theory]
    [InlineData(true, "finished")]
    [InlineData(false, "failed")]
    public async Task Every_run_is_written_to_the_custody_log_Async(bool evidenceExists, string outcome)
    {
        var casePath = Path.Combine(_dir, "case.cinder");
        var store = new CaseStore(casePath);
        var log = new CustodyLog(store);
        var created = await new CaseService(store, log).CreateAsync("Demo", "examiner", null);
        ActiveCaseContext.Set(new CaseSession(created.Id, "Demo", "examiner", casePath, DateTimeOffset.UtcNow));
        var input = evidenceExists ? Evidence() : Path.Combine(_dir, "missing.bin");
        var tool = new WorkflowsTool { OutputFolder = _out };
        var file = Save(Node("h", "hash", input), Node("r", "report", "summary.md"));
        await tool.LoadFileAsync(file, default);

        await tool.RunCommand.ExecuteAsync(null);

        var entry = (await log.ListAsync(created.Id, default)).Last();
        entry.Action.Should().Be(CustodyAction.ParserRan);
        using var details = JsonDocument.Parse(entry.DetailsJson);
        details.RootElement.GetProperty("Tool").GetString().Should().Be("workflows");
        details.RootElement.GetProperty("Outcome").GetString().Should().Be(outcome);
        details.RootElement.GetProperty("WorkflowSha256").GetString().Should()
            .Be(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(file))));
        details.RootElement.GetProperty("Steps")[1].GetProperty("Writes").GetString().Should().Be(Path.Combine(_out, "summary.md"));
    }
}
