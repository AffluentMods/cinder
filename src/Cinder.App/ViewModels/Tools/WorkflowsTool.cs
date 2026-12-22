using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// WORKFLOWS — load JSON + view nodes.
// =====================================================================================

public sealed partial class WorkflowsTool
{
    public ObservableCollection<Cinder.Workflow.WorkflowNode> Nodes { get; } = new();

    /// <summary>One row of execution output per step, filled in by Run.</summary>
    public ObservableCollection<WorkflowExecutionRow> Outputs { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkflow))]
    private string? _path;

    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private bool _isRunning;

    private Cinder.Workflow.Workflow? _loaded;

    /// <summary>A workflow is loaded and ready to run (the path alone is not enough: the file may have failed to parse).</summary>
    public bool HasWorkflow => _loaded is not null;

    [RelayCommand]
    private async Task LoadAsync(CancellationToken ct)
    {
        var p = await ToolDialog.PickFileAsync("Open a workflow file", "Workflow", "*.json");
        if (string.IsNullOrEmpty(p)) return;
        // Forget the previous workflow first. Otherwise a file that fails to load leaves the
        // old steps in memory under the new file's name, and Run executes the wrong thing.
        _loaded = null;
        Nodes.Clear();
        Outputs.Clear();
        Path = p;
        try
        {
            var json = await File.ReadAllTextAsync(p, ct);
            var workflow = Cinder.Workflow.Workflow.FromJson(json);
            foreach (var n in workflow.TopologicalOrder()) Nodes.Add(n);
            _loaded = workflow;
            StatusLine = Nodes.Count == 0
                ? "This workflow has no steps."
                : $"{Nodes.Count:N0} step{(Nodes.Count == 1 ? "" : "s")} loaded, in the order they will run.";
        }
        catch (Exception ex)
        {
            Nodes.Clear();
            StatusLine = $"Could not read {System.IO.Path.GetFileName(p)} as a workflow: {ex.Message}";
        }
        OnPropertyChanged(nameof(HasWorkflow));
    }

    /// <summary>
    /// Run the loaded workflow. Each step's handler runs in order; results land in
    /// <see cref="Outputs"/>. A step that throws stops the run and is reported as failed.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken ct)
    {
        if (_loaded is not { } workflow)
        {
            StatusLine = "Open a workflow file first.";
            return;
        }
        Outputs.Clear();
        IsRunning = true;
        StatusLine = "Running…";
        try
        {
            var runner = WorkflowHandlers.BuildRunner(Outputs);
            await Task.Run(() => runner.RunAsync(workflow, ct), ct);
            var failed = Outputs.Count(o => string.Equals(o.Status, "failed", StringComparison.OrdinalIgnoreCase));
            StatusLine = failed > 0
                ? $"Finished with {failed:N0} failed step{(failed == 1 ? "" : "s")} out of {Outputs.Count:N0}. See the Result column."
                : $"Finished: {Outputs.Count:N0} step{(Outputs.Count == 1 ? "" : "s")} ran.";
        }
        catch (OperationCanceledException)
        {
            StatusLine = $"Stopped after {Outputs.Count:N0} step{(Outputs.Count == 1 ? "" : "s")}.";
        }
        catch (Exception ex)
        {
            Outputs.Add(new WorkflowExecutionRow("", "", "failed", ex.Message));
            StatusLine = ex.Message;
        }
        finally
        {
            IsRunning = false;
        }
    }
}

/// <summary>One execution row shown in the Workflows results pane.</summary>
public sealed record WorkflowExecutionRow(string NodeId, string Kind, string Status, string Result);
