using System.Collections.ObjectModel;
using System.Text;
using Cinder.AI;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Cinder.App.ViewModels;

/// <summary>One case's conversation: what is on screen, and what is sent.</summary>
internal sealed class AiConversation(CaseSession? session)
{
    private const string OnThisComputer = "";
    private string? _destination;
    private string? _shape;

    public CaseSession? Case { get; set; } = session;
    public ObservableCollection<ChatMessageVm> Messages { get; } = new();

    /// <summary>
    /// Every message as the provider needs it, tool steps included. Only ever added to at the
    /// end: some providers sign their turns and refuse a conversation that was edited.
    /// </summary>
    public List<AiMessage> History { get; } = [];

    /// <summary>The remote host the examiner has allowed to see this case's workspace.</summary>
    public string? SharedWith { get; set; }

    /// <summary>What was typed but not sent when the examiner moved to another case.</summary>
    public string Draft { get; set; } = "";

    /// <summary>
    /// Called before each question. A conversation held with one service is not passed on to
    /// another: it may hold evidence the examiner showed only to a model on this computer.
    /// </summary>
    /// <param name="destination">The remote host, or null for this computer.</param>
    /// <param name="shape">Everything about the request that is not the conversation. Signed turns are only valid while it stays the same.</param>
    public void PrepareFor(string? destination, string shape)
    {
        var to = destination ?? OnThisComputer;
        if (_destination is not null && _destination != to && to != OnThisComputer)
        {
            Forget($"Now talking to {destination}. Earlier messages stay on screen but are not sent there.");
        }
        _destination = to;
        if (_shape is not null && _shape != shape)
        {
            for (var i = 0; i < History.Count; i++)
            {
                History[i] = History[i] with { ProviderContent = null };
            }
        }
        _shape = shape;
    }

    public void Forget(string reason)
    {
        if (History.Count > 0)
        {
            History.Clear();
            Messages.Add(new ChatMessageVm("notice", "") { Notice = reason });
        }
    }

    /// <summary>Every tool call must have a result before anything else can be said.</summary>
    public void CloseOpenToolCalls()
    {
        var asked = History.FindLastIndex(m => m.ToolCalls is { Count: > 0 });
        if (asked < 0)
        {
            return;
        }
        var answered = History.Skip(asked + 1).Select(m => m.ToolCallId).ToHashSet();
        foreach (var call in History[asked].ToolCalls!.Where(c => !answered.Contains(c.Id)).ToArray())
        {
            History.Add(new AiMessage(
                "tool", "Stopped by the examiner before it finished.",
                ToolCallId: call.Id, ToolName: call.Name, IsError: true));
        }
    }
}

/// <summary>Shows a reply as it arrives, one update at a time however fast the pieces come.</summary>
internal sealed class LiveText(ChatMessageVm target, Action<Action> onUi) : IDisposable
{
    private readonly string _before = target.Content.Length == 0 ? "" : target.Content + "\n\n";
    private readonly StringBuilder _text = new();
    private bool _queued;
    private bool _closed;

    /// <summary>What had arrived when the reply was interrupted. Null after <see cref="Finish"/>.</summary>
    public string? Interrupted { get; private set; }

    public void Append(string piece)
    {
        lock (_text)
        {
            _text.Append(piece);
            if (_queued)
            {
                return;
            }
            _queued = true;
        }
        onUi(Show);
    }

    private void Show()
    {
        string now;
        lock (_text)
        {
            _queued = false;
            if (_closed)
            {
                return;
            }
            now = _text.ToString();
        }
        target.Content = _before + now;
    }

    public void Finish(string whole)
    {
        lock (_text)
        {
            _closed = true;
        }
        target.Content = string.IsNullOrWhiteSpace(whole) ? _before.TrimEnd() : _before + whole;
    }

    /// <summary>Without <see cref="Finish"/> the reply was interrupted; what had arrived is kept.</summary>
    public void Dispose()
    {
        lock (_text)
        {
            if (_closed)
            {
                return;
            }
            _closed = true;
            Interrupted = _text.ToString();
        }
        target.Content = Interrupted.Length == 0 ? _before.TrimEnd() : _before + Interrupted;
        target.PartialText = Interrupted;
    }
}

public sealed partial class ChatMessageVm : ViewModelBase
{
    [ObservableProperty]
    private string _content;

    /// <summary>Something about the message itself: it was cut off, declined, or answered by another model.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    private string? _notice;

    [ObservableProperty]
    private bool _isContextShown;

    public string Role { get; }
    public string? Author { get; init; }
    public bool IsUser => Role == "user";
    public string RoleLabel => IsUser ? "YOU" : Role == "notice" ? "CINDER" : Author ?? "ASSISTANT";
    public bool HasNotice => !string.IsNullOrEmpty(Notice);

    /// <summary>The workspace state that went along with a question, exactly as sent.</summary>
    public string? SentContext { get; init; }
    public bool HasSentContext => SentContext is not null;

    /// <summary>Text of a reply that was interrupted, not yet part of the conversation's history.</summary>
    internal string? PartialText { get; set; }

    public ObservableCollection<ToolStepVm> ToolSteps { get; } = new();
    public bool HasToolSteps => ToolSteps.Count > 0;

    public ChatMessageVm(string role, string content)
    {
        Role = role;
        _content = content;
        ToolSteps.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasToolSteps));
    }

    [RelayCommand]
    private void ToggleContext() => IsContextShown = !IsContextShown;
}

public sealed partial class ToolStepVm : ViewModelBase
{
    public string ToolName { get; }
    public string ArgumentsJson { get; }

    [ObservableProperty]
    private string _status = "running";

    [ObservableProperty]
    private string _debugSummary = "Running...";

    [ObservableProperty]
    private string _outputPreview = "";

    [ObservableProperty]
    private bool _isExpanded;

    public ToolStepVm(string toolName, string argumentsJson)
    {
        ToolName = toolName;
        ArgumentsJson = argumentsJson;
    }

    public void MarkComplete(bool succeeded, bool rejected, string debugSummary, string output)
    {
        Status = rejected ? "rejected" : succeeded ? "ok" : "error";
        DebugSummary = debugSummary;
        OutputPreview = output.Length <= 1200 ? output : output[..1200] + "\n... (truncated)";
    }

    public void MarkStopped()
    {
        Status = "stopped";
        DebugSummary = "stopped before it finished";
    }

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;
}

/// <summary>A tool call waiting for the examiner's answer.</summary>
public sealed partial class PendingApprovalVm : ViewModelBase
{
    private readonly Action<ToolApprovalDecision> _resolve;

    public string ToolName { get; }
    public string Source { get; }

    /// <summary>The model or program asking. An outside program states its own name; nothing checks it.</summary>
    public string? Client { get; }

    public string HumanSummary { get; }
    public string ArgumentsJson { get; }
    public bool IsReadOnly { get; }

    public string BadgeText => IsReadOnly ? "READ" : "ACTION";

    public string AskedBy => Source == "MCP"
        ? $"Asked by an outside program{(Client is null ? "" : $" calling itself \"{Client}\"")}, through the MCP server"
        : $"Asked by {Client ?? "the assistant"}";

    public PendingApprovalVm(CinderToolCallRequest request, Action<ToolApprovalDecision> resolve)
    {
        ArgumentNullException.ThrowIfNull(request);
        _resolve = resolve;
        ToolName = request.ToolName;
        Source = request.Source;
        Client = request.Client;
        HumanSummary = request.HumanSummary;
        ArgumentsJson = request.ArgumentsJson;
        IsReadOnly = request.IsReadOnly;
    }

    [RelayCommand]
    private void Approve() => _resolve(ToolApprovalDecision.Approve);

    [RelayCommand]
    private void ApproveReadOnlySession() => _resolve(ToolApprovalDecision.ApproveReadOnlySession);

    [RelayCommand]
    private void Reject() => _resolve(ToolApprovalDecision.Reject);
}
