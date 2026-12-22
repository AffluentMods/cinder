using System.Collections.ObjectModel;
using Avalonia.Platform.Storage;
using Cinder.App.Services;
using Cinder.Core.Custody;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels.Tools;

// =====================================================================================
// WORKFLOWS: load JSON, show what every step reads and writes, run it.
// =====================================================================================

public sealed partial class WorkflowsTool
{
    /// <summary>Every step with the exact files it reads and writes, in run order.</summary>
    public ObservableCollection<WorkflowPlanStep> Nodes { get; } = new();

    /// <summary>One row of execution output per step, filled in by Run.</summary>
    public ObservableCollection<WorkflowExecutionRow> Outputs { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasWorkflow))]
    private string? _path;

    /// <summary>The only folder a run may create files in. Picked by the examiner, never by the workflow file.</summary>
    [ObservableProperty] private string? _outputFolder;

    [ObservableProperty] private string? _statusLine;
    [ObservableProperty] private bool _isRunning;

    private Cinder.Workflow.Workflow? _loaded;
    private WorkflowPlan? _plan;
    private string? _workflowSha256;

    /// <summary>A workflow is loaded and ready to run (the path alone is not enough: the file may have failed to parse).</summary>
    public bool HasWorkflow => _loaded is not null;

    /// <summary>A step in this workflow creates files, so an output folder is needed.</summary>
    [ObservableProperty] private bool _writesFiles;

    [RelayCommand]
    private async Task LoadAsync(CancellationToken ct)
    {
        var p = await ToolDialog.PickFileAsync("Open a workflow file", "Workflow", "*.json");
        if (string.IsNullOrEmpty(p)) return;
        await LoadFileAsync(p, ct);
    }

    internal async Task LoadFileAsync(string p, CancellationToken ct)
    {
        // Forget the previous workflow first. Otherwise a file that fails to load leaves the
        // old steps in memory under the new file's name, and Run executes the wrong thing.
        _loaded = null;
        _plan = null;
        _workflowSha256 = null;
        Nodes.Clear();
        Outputs.Clear();
        Path = p;
        try
        {
            // Hashed and parsed from one read, so the custody entry names the file that ran.
            var bytes = await File.ReadAllBytesAsync(p, ct);
            using var reader = new StreamReader(new MemoryStream(bytes));
            _loaded = Cinder.Workflow.Workflow.FromJson(await reader.ReadToEndAsync(ct));
            _workflowSha256 = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
            // Checked without a folder first: a broken file is not loaded at all, while a file that
            // only asks for the wrong place stays open so another folder can be picked.
            WritesFiles = MakePlan(null).WritesFiles;
        }
        catch (Exception ex)
        {
            _loaded = null;
            WritesFiles = false;
            StatusLine = $"Could not read {System.IO.Path.GetFileName(p)} as a workflow: {ex.Message}";
        }
        OnPropertyChanged(nameof(HasWorkflow));
        ShowPlan();
    }

    [RelayCommand]
    private async Task PickOutputFolderAsync(CancellationToken ct)
    {
        var owner = (Avalonia.Application.Current?.ApplicationLifetime
            as Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null) return;
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Pick the folder this workflow may write its results to",
        });
        ct.ThrowIfCancellationRequested();
        if (folders.FirstOrDefault()?.TryGetLocalPath() is { Length: > 0 } picked)
        {
            OutputFolder = picked;
        }
    }

    partial void OnOutputFolderChanged(string? value) => ShowPlan();

    private WorkflowPlan MakePlan(string? outputFolder) =>
        WorkflowPlan.Create(_loaded!, System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(Path!))!, outputFolder);

    /// <summary>Works out every path again and shows the result. A plan that is not allowed leaves nothing to run.</summary>
    private void ShowPlan()
    {
        if (_loaded is null)
        {
            return;
        }
        _plan = null;
        Nodes.Clear();
        WorkflowPlan plan;
        try
        {
            plan = MakePlan(OutputFolder);
        }
        catch (Exception ex)
        {
            StatusLine = ex.Message;
            return;
        }
        foreach (var step in plan.Steps) Nodes.Add(step);
        _plan = plan;
        StatusLine = Nodes.Count == 0
            ? "This workflow has no steps."
            : $"{Nodes.Count:N0} step{(Nodes.Count == 1 ? "" : "s")} loaded, in the order they will run. "
              + (plan.WritesFiles && OutputFolder is null
                  ? "Choose an output folder, then check what each step writes before you run it."
                  : "Check what each step reads and writes before you run it.");
    }

    /// <summary>
    /// Run the loaded workflow. Each step's handler runs in order; results land in
    /// <see cref="Outputs"/>. A step that throws stops the run and is reported as failed.
    /// Every run, finished or not, goes in the custody log of the case that was open.
    /// </summary>
    [RelayCommand(IncludeCancelCommand = true)]
    private async Task RunAsync(CancellationToken ct)
    {
        if (_loaded is null)
        {
            StatusLine = "Open a workflow file first.";
            return;
        }
        if (_plan is not { } plan)
        {
            // Planning failed: say why again rather than run something that was not shown.
            ShowPlan();
            return;
        }
        if (plan.WritesFiles && OutputFolder is null)
        {
            StatusLine = "This workflow writes files. Choose an output folder first, then check the paths shown for each step.";
            return;
        }
        try
        {
            plan.EnsureNothingIsOverwritten();
        }
        catch (InvalidOperationException ex)
        {
            StatusLine = ex.Message;
            return;
        }

        var custodyCase = ActiveCaseContext.Current;
        var file = Path;
        var sha256 = _workflowSha256;
        var done = new System.Collections.Concurrent.ConcurrentQueue<WorkflowExecutionRow>();
        string outcome;
        string? problem = null;
        Outputs.Clear();
        IsRunning = true;
        StatusLine = "Running…";
        try
        {
            var runner = WorkflowHandlers.BuildRunner(row =>
            {
                done.Enqueue(row);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => Outputs.Add(row));
            });
            await Task.Run(() => runner.RunAsync(plan.Resolved, ct), ct);
            outcome = "finished";
            var failed = done.Count(o => string.Equals(o.Status, "failed", StringComparison.OrdinalIgnoreCase));
            StatusLine = failed > 0
                ? $"Finished with {failed:N0} failed step{(failed == 1 ? "" : "s")} out of {done.Count:N0}. See the Result column."
                : $"Finished: {done.Count:N0} step{(done.Count == 1 ? "" : "s")} ran.";
        }
        catch (OperationCanceledException)
        {
            outcome = "stopped";
            StatusLine = $"Stopped after {done.Count:N0} step{(done.Count == 1 ? "" : "s")}.";
        }
        catch (Exception ex)
        {
            outcome = "failed";
            problem = ex.Message;
            Outputs.Add(new WorkflowExecutionRow("", "", "failed", ex.Message));
            StatusLine = ex.Message;
        }
        finally
        {
            IsRunning = false;
        }
        await ActiveCaseContext.LogAsync(custodyCase, CustodyAction.ParserRan, new
        {
            Tool = Id,
            Workflow = file,
            WorkflowSha256 = sha256,
            Outcome = outcome,
            Problem = problem,
            Steps = plan.Steps.Select(s => new { s.Id, s.Kind, s.Reads, s.Writes }).ToArray(),
            Results = done.Select(r => new { r.NodeId, r.Status, r.Result }).ToArray(),
        }, CancellationToken.None);
    }
}

/// <summary>One execution row shown in the Workflows results pane.</summary>
public sealed record WorkflowExecutionRow(string NodeId, string Kind, string Status, string Result);
