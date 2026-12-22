using System.Globalization;
using System.Text.Json;
using Cinder.Workflow;

namespace Cinder.App.ViewModels.Tools;

/// <summary>One step as the examiner sees it before pressing Run: what it reads and what it writes.</summary>
/// <param name="Id">The step's name in the workflow file.</param>
/// <param name="Kind">What it does.</param>
/// <param name="Reads">The file it opens, or where its input comes from.</param>
/// <param name="Writes">The file or folder it creates, or an empty string when it writes nothing.</param>
public sealed record WorkflowPlanStep(string Id, string Kind, string Reads, string Writes);

/// <summary>
/// A workflow file turned into exactly what running it will do.
///
/// <para>A workflow file is handed from one examiner to another, so it is treated as untrusted
/// input. Without this, a step's own "path" decided where Cinder wrote, and the only thing shown
/// before Run was the step's name: a file from someone else could replace any file the examiner
/// can write. Here every path is resolved first and shown, anything a step writes has to be
/// inside the folder the examiner picked, and nothing that already exists is written over.</para>
/// </summary>
internal sealed class WorkflowPlan
{
    /// <summary>The steps in run order.</summary>
    public required IReadOnlyList<WorkflowPlanStep> Steps { get; init; }

    /// <summary>The workflow with every path made absolute. This is what is run, so it is what was shown.</summary>
    public required Cinder.Workflow.Workflow Resolved { get; init; }

    /// <summary>Every file or folder the run creates.</summary>
    public required IReadOnlyList<string> Outputs { get; init; }

    /// <summary>True when a step writes something, so an output folder has to be picked before it can run.</summary>
    public required bool WritesFiles { get; init; }

    /// <param name="workflow">The parsed workflow file.</param>
    /// <param name="workflowFolder">Relative input paths are looked up here: the folder the workflow file is in.</param>
    /// <param name="outputFolder">The folder the examiner picked for results, or null when none is picked yet.</param>
    /// <exception cref="WorkflowDefinitionException">The workflow is invalid, or a step wants to write outside the folder.</exception>
    public static WorkflowPlan Create(Cinder.Workflow.Workflow workflow, string workflowFolder, string? outputFolder)
    {
        var steps = new List<WorkflowPlanStep>();
        var nodes = new List<WorkflowNode>();
        var outputs = new HashSet<string>(PathComparer);
        var writes = false;
        foreach (var node in workflow.TopologicalOrder())
        {
            // "Parameters": null in the JSON overwrites the initialiser.
            var parameters = new Dictionary<string, JsonElement>(node.Parameters ?? [], StringComparer.Ordinal);
            var reads = "";
            var writesTo = "";
            if (OutputOf(node.Kind) is { } output)
            {
                writes = true;
                var wanted = Text(node, parameters, output.Parameter);
                if (outputFolder is null)
                {
                    writesTo = "Choose an output folder" + (wanted is null ? "" : $" (the file asks for {wanted})");
                }
                else
                {
                    writesTo = ResolveOutput(node, wanted ?? DefaultName(node, output.DefaultSuffix), outputFolder);
                    if (!outputs.Add(writesTo))
                    {
                        throw new WorkflowDefinitionException($"Step \"{node.Id}\" writes to {writesTo}, which an earlier step already writes to.");
                    }
                    parameters[output.Parameter] = JsonSerializer.SerializeToElement(writesTo);
                }
            }
            if (ReadsFile(node.Kind))
            {
                if (Text(node, parameters, "path") is { } input)
                {
                    reads = FullPath(node, input, workflowFolder);
                    parameters["path"] = JsonSerializer.SerializeToElement(reads);
                }
                else
                {
                    reads = "The file from an earlier step";
                }
            }
            else if (node.Kind is "report" or "index")
            {
                reads = "The results of the earlier steps";
            }
            steps.Add(new WorkflowPlanStep(node.Id, node.Kind, reads, writesTo));
            nodes.Add(new WorkflowNode { Id = node.Id, Kind = node.Kind, Parameters = parameters });
        }
        return new WorkflowPlan
        {
            Steps = steps,
            Outputs = [.. outputs],
            WritesFiles = writes,
            Resolved = new Cinder.Workflow.Workflow { Id = workflow.Id, Name = workflow.Name, Nodes = nodes, Edges = workflow.Edges },
        };
    }

    /// <summary>
    /// Throws, naming the first one, when something the run would create is already there. A
    /// repeated run needs a new folder, so an earlier result is never replaced or mixed into.
    /// </summary>
    public void EnsureNothingIsOverwritten()
    {
        foreach (var path in Outputs)
        {
            if (Path.Exists(path))
            {
                throw new InvalidOperationException($"{path} already exists. Choose another output folder; a workflow never writes over an earlier result.");
            }
        }
    }

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static (string Parameter, string DefaultSuffix)? OutputOf(string kind) => kind switch
    {
        "report" => ("path", ".md"),
        "index" => ("path", ""),
        "carve" => ("output", ""),
        _ => null,
    };

    private static bool ReadsFile(string kind) => kind is "open-image" or "hash" or "registry" or "fs-enumerate" or "carve";

    /// <summary>A plain file name from the step's id: letters, digits, dot, dash and underscore only.</summary>
    private static string DefaultName(WorkflowNode node, string suffix)
    {
        var safe = string.Concat(node.Id.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        return $"{node.Kind}-{safe}{suffix}";
    }

    private static string? Text(WorkflowNode node, Dictionary<string, JsonElement> parameters, string name)
    {
        if (!parameters.TryGetValue(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }
        if (value.ValueKind != JsonValueKind.String)
        {
            throw new WorkflowDefinitionException($"Step \"{node.Id}\" has a \"{name}\" setting that is not text.");
        }
        var text = value.GetString();
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }
        // A line break or a right-to-left mark makes the path on screen a different path from the one used.
        if (text.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format))
        {
            throw new WorkflowDefinitionException($"Step \"{node.Id}\" has a \"{name}\" setting with hidden or control characters in it.");
        }
        return text;
    }

    private static string FullPath(WorkflowNode node, string path, string folder)
    {
        try
        {
            return Path.GetFullPath(path, Path.GetFullPath(folder));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new WorkflowDefinitionException($"Step \"{node.Id}\" has a path that cannot be used: {path}");
        }
    }

    private static string ResolveOutput(WorkflowNode node, string wanted, string outputFolder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(outputFolder));
        var full = FullPath(node, wanted, root);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(prefix, comparison) || full.Length == prefix.Length)
        {
            throw new WorkflowDefinitionException(
                $"Step \"{node.Id}\" ({node.Kind}) wants to write to {full}, which is outside the output folder {root}. Nothing was run.");
        }
        // On Windows "report.md:x" is a hidden stream inside another file, not a file of its own.
        if (OperatingSystem.IsWindows() && full.AsSpan(prefix.Length).Contains(':'))
        {
            throw new WorkflowDefinitionException($"Step \"{node.Id}\" ({node.Kind}) has an output name with a colon in it: {wanted}");
        }
        // A link inside the folder would lead the write back out of it.
        for (var dir = Path.GetDirectoryName(full); dir is not null && dir.Length > root.Length; dir = Path.GetDirectoryName(dir))
        {
            if (new DirectoryInfo(dir) is { Exists: true, LinkTarget: not null })
            {
                throw new WorkflowDefinitionException($"Step \"{node.Id}\" ({node.Kind}) wants to write through the link {dir}, which leads out of the output folder.");
            }
        }
        return full;
    }
}
