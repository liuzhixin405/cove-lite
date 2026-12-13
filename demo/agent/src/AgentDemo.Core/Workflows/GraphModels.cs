using System.Text.Json;

namespace AgentDemo.Core.Workflows;

/// <summary>How a workflow run ended.</summary>
public enum WorkflowStatus
{
    /// <summary>The workflow reached its end.</summary>
    Completed,

    /// <summary>A node asked a question; resume the run with the answer.</summary>
    Paused,

    /// <summary>A node threw, the step limit was reached, or an edge pointed nowhere.</summary>
    Failed
}

/// <summary>
/// The state of a workflow run: the outputs of the nodes (and the human answers) by key, the node that runs next, and the
/// nodes already visited in order. It is an immutable value that can be written to JSON and read back, so a paused run
/// can be stored and resumed later.
/// </summary>
public sealed record GraphState
{
    /// <summary>Values by key. A node's output is stored under the node's name, a human answer under <c>human:&lt;node&gt;</c>.</summary>
    public IReadOnlyDictionary<string, string> Values { get; init; } = new Dictionary<string, string>();

    /// <summary>The node that runs next (when paused: the node that asked), or <c>null</c> before the start and after the end.</summary>
    public string? CurrentNode { get; init; }

    /// <summary>Names of the nodes that finished, in order (a node that runs twice appears twice).</summary>
    public IReadOnlyList<string> Visited { get; init; } = [];

    /// <summary>A state with the given values and nothing visited.</summary>
    public static GraphState From(IReadOnlyDictionary<string, string>? values = null) => new()
    {
        Values = values == null ? new Dictionary<string, string>() : new Dictionary<string, string>(values)
    };

    /// <summary>Returns a copy with <paramref name="key"/> set to <paramref name="value"/>.</summary>
    public GraphState WithValue(string key, string value)
    {
        var values = new Dictionary<string, string>(Values) { [key] = value };
        return this with { Values = values };
    }

    /// <summary>Returns a copy with the node appended to <see cref="Visited"/>.</summary>
    public GraphState WithVisited(string node) => this with { Visited = [.. Visited, node] };

    /// <summary>Returns a copy whose <see cref="CurrentNode"/> is <paramref name="node"/>.</summary>
    public GraphState WithCurrent(string? node) => this with { CurrentNode = node };

    /// <summary>Writes the state as JSON.</summary>
    public string ToJson() => JsonSerializer.Serialize(this);

    /// <summary>Reads a state written by <see cref="ToJson"/>; text that is not a state throws <see cref="InvalidDataException"/>.</summary>
    public static GraphState FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<GraphState>(json) ?? throw new InvalidDataException("工作流状态为空");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"工作流状态不是有效的 JSON：{exception.Message}", exception);
        }
    }
}

/// <summary>What a node returns: its output, or a question for a human.</summary>
public sealed record NodeResult
{
    private NodeResult()
    {
    }

    /// <summary>The output of a finished node; <c>null</c> when the node asks a question.</summary>
    public string? Output { get; private init; }

    /// <summary>The question for a human; <c>null</c> when the node finished.</summary>
    public string? Question { get; private init; }

    /// <summary>The node finished with this output.</summary>
    public static NodeResult Continue(string output) => new() { Output = output };

    /// <summary>The node cannot go on without a human answer.</summary>
    public static NodeResult NeedsHumanInput(string question) => new() { Question = question };
}

/// <summary>The result of running or resuming a workflow.</summary>
/// <param name="Status">How the run ended.</param>
/// <param name="State">The state at the end (when paused, the state to resume from).</param>
/// <param name="Question">The question to answer when <paramref name="Status"/> is <see cref="WorkflowStatus.Paused"/>.</param>
/// <param name="Error">Why the run failed when <paramref name="Status"/> is <see cref="WorkflowStatus.Failed"/> (for example <c>max_steps</c>).</param>
public sealed record WorkflowRunResult(WorkflowStatus Status, GraphState State, string? Question = null, string? Error = null);
