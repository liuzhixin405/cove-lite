using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.A2a;

/// <summary>What one run of a remote agent gave.</summary>
/// <param name="Task">The task in its final (or interrupted) state.</param>
/// <param name="Text">The text of the answer: the text parts of all artifacts, in order, joined with line breaks; with no artifacts the text parts of the status message.</param>
public sealed record RemoteRun(A2aTask Task, string Text);

/// <summary>An agent that runs on another server and is reached with A2A (chapter 15; chapter 7: a remote agent is a delegation target like any other).</summary>
public sealed class RemoteAgent : IAgent
{
    private readonly A2aClient _client;
    private readonly AgentCard _card;

    /// <summary>Creates the agent.</summary>
    public RemoteAgent(A2aClient client, AgentCard card)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
        _card = card ?? throw new ArgumentNullException(nameof(card));
    }

    /// <summary>The name in the card.</summary>
    public string Name => _card.Name;

    /// <summary>The description in the card.</summary>
    public string Description => _card.Description;

    /// <summary>The key in the shared state that remembers the conversation with this agent: <c>a2a:&lt;name&gt;:contextId</c>.</summary>
    public string ContextKey => $"a2a:{_card.Name}:contextId";

    /// <summary>
    /// Sends <c>context.Input</c> to the remote agent in the conversation remembered in <c>context.State</c> (none yet: a new one) with
    /// <c>returnImmediately</c>, so no HTTP request waits for the whole remote run, then polls until the task ends
    /// or needs the caller (see <see cref="A2aClient.WaitForCompletionAsync"/>; a task that is already in such a state is not asked again), remembers the
    /// <c>contextId</c> of the task in the state (when it is not empty), and returns the task with its text. <see cref="TimeoutException"/> and
    /// <see cref="A2aException"/> of the client are not caught.
    /// </summary>
    public async Task<RemoteRun> ExecuteAsync(AgentContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var contextId = context.State.Get(ContextKey);
        var task = await _client.SendMessageAsync(_card, context.Input, contextId, returnImmediately: true, cancellationToken);
        if (!A2aTaskStates.IsTerminal(task.Status.State) && !A2aTaskStates.IsInterrupted(task.Status.State))
        {
            task = await _client.WaitForCompletionAsync(_card, task.Id, cancellationToken);
        }

        if (!string.IsNullOrEmpty(task.ContextId))
        {
            context.State.Set(ContextKey, task.ContextId);
        }

        return new RemoteRun(task, ExtractText(task));
    }

    /// <summary>
    /// Runs the remote agent (<see cref="ExecuteAsync"/>) and turns the result into an outcome. <c>Completed</c> → <c>AgentOutcome(true, text)</c>.
    /// <c>Failed</c> or <c>Rejected</c> → <c>AgentOutcome(false, text)</c> with <c>Error = "远程任务 &lt;state&gt;：&lt;text&gt;"</c> (<c>&lt;state&gt;</c> is the enum name, for example <c>Failed</c>).
    /// <c>Canceled</c> → <c>AgentOutcome(false, text)</c> with <c>Error = "远程任务已取消"</c>.
    /// <c>InputRequired</c> → <c>AgentOutcome(false, "远程智能体需要更多输入：&lt;status message text&gt;")</c> (the status message text is
    /// <c>RemoteRun.Text</c>), <c>AuthRequired</c> → the same with <c>远程智能体需要认证：</c>. Any other state (not possible after <c>ExecuteAsync</c>) →
    /// <c>AgentOutcome(false, text)</c> with <c>Error = "远程任务状态异常：&lt;state&gt;"</c>. <see cref="TimeoutException"/> → <c>AgentOutcome(false, "")</c> with
    /// <c>Error = "远程调用超时：&lt;message&gt;"</c>, and so does an HTTP request that timed out (a <see cref="TaskCanceledException"/> without
    /// cancellation of the caller); <see cref="A2aException"/> → <c>AgentOutcome(false, "")</c> with <c>Error = "A2A 错误 &lt;code&gt;：&lt;message&gt;"</c>;
    /// <see cref="HttpRequestException"/> → <c>AgentOutcome(false, "")</c> with <c>Error = "连不上远程智能体：&lt;message&gt;"</c>. These are failed outcomes
    /// rather than exceptions, so that a model does not retry the call and start one more remote task each time.
    /// Cancellation by the caller is not caught.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        RemoteRun run;
        try
        {
            run = await ExecuteAsync(context, cancellationToken);
        }
        catch (TimeoutException exception)
        {
            return new AgentOutcome(false, "") { Error = $"远程调用超时：{exception.Message}" };
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return new AgentOutcome(false, "") { Error = $"远程调用超时：{exception.Message}" };
        }
        catch (A2aException exception)
        {
            return new AgentOutcome(false, "") { Error = $"A2A 错误 {exception.Code}：{exception.Message}" };
        }
        catch (HttpRequestException exception)
        {
            return new AgentOutcome(false, "") { Error = $"连不上远程智能体：{exception.Message}" };
        }

        var state = run.Task.Status.State;
        return state switch
        {
            A2aTaskState.Completed => new AgentOutcome(true, run.Text),
            A2aTaskState.Failed or A2aTaskState.Rejected => new AgentOutcome(false, run.Text) { Error = $"远程任务 {state}：{run.Text}" },
            A2aTaskState.Canceled => new AgentOutcome(false, run.Text) { Error = "远程任务已取消" },
            A2aTaskState.InputRequired => new AgentOutcome(false, $"远程智能体需要更多输入：{run.Text}"),
            A2aTaskState.AuthRequired => new AgentOutcome(false, $"远程智能体需要认证：{run.Text}"),
            _ => new AgentOutcome(false, run.Text) { Error = $"远程任务状态异常：{state}" }
        };
    }

    /// <summary>Makes a tool that lets a model call this agent; the tool shares the state and depth of <paramref name="parentContext"/>.</summary>
    public RemoteAgentTool ToTool(AgentContext parentContext, int maxDepth) => new(this, parentContext, maxDepth);

    private static string ExtractText(A2aTask task)
    {
        var parts = task.Artifacts is { Count: > 0 }
            ? task.Artifacts.SelectMany(artifact => artifact.Parts)
            : task.Status.Message?.Parts ?? [];
        return string.Join("\n", parts.Where(part => part.Text != null).Select(part => part.Text));
    }
}

/// <summary>A remote agent as a tool (<c>a2a__&lt;name&gt;</c>), for the model of the local agent.</summary>
public sealed class RemoteAgentTool : IAgentTool
{
    private readonly RemoteAgent _agent;
    private readonly AgentContext _parentContext;
    private readonly int _maxDepth;

    /// <summary>Creates the tool; use <see cref="RemoteAgent.ToTool"/>.</summary>
    public RemoteAgentTool(RemoteAgent agent, AgentContext parentContext, int maxDepth)
    {
        _agent = agent ?? throw new ArgumentNullException(nameof(agent));
        _parentContext = parentContext ?? throw new ArgumentNullException(nameof(parentContext));
        _maxDepth = maxDepth;
        Name = "a2a__" + new string(agent.Name.ToLowerInvariant().Select(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' ? character : '_').ToArray());
    }

    /// <summary><c>a2a__</c> and the card name in lower case with every character outside <c>[a-z0-9_]</c> replaced by <c>_</c>.</summary>
    public string Name { get; }

    /// <summary>The description in the card.</summary>
    public string Description => _agent.Description;

    /// <summary>One required string parameter, <c>input</c>.</summary>
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{"input":{"type":"string","description":"what to ask the remote agent"}},"required":["input"]}
        """)!.AsObject();

    /// <summary>Always <see cref="ToolRisk.External"/>.</summary>
    public ToolRisk Risk => ToolRisk.External;

    /// <summary>
    /// When <c>parentContext.Depth + 1 &gt; maxDepth</c> nothing is sent and the result is <c>Fail(Blocked, "超过最大嵌套深度 &lt;maxDepth&gt;")</c>.
    /// Otherwise <c>input</c> (a required string argument) goes to <see cref="RemoteAgent.ExecuteAsync"/> with <c>parentContext.WithInput(input)</c>. <c>Completed</c> →
    /// <c>Ok(text)</c>; <c>Failed</c>, <c>Rejected</c> or <c>Canceled</c> → <c>Fail(Failed, text)</c> (when the text is empty <c>远程任务 &lt;state&gt;</c>);
    /// <c>InputRequired</c> → <c>Fail(Failed, "远程智能体需要更多输入：&lt;text&gt;")</c>, <c>AuthRequired</c> → the same with <c>远程智能体需要认证：</c>.
    /// <see cref="TimeoutException"/>, and an HTTP request that timed out (a <see cref="TaskCanceledException"/> without the caller's
    /// cancellation) → <c>Fail(Transient, "远程调用超时：&lt;message&gt;")</c>; <see cref="HttpRequestException"/> →
    /// <c>Fail(Transient, "连不上远程智能体：&lt;message&gt;")</c>; <see cref="A2aException"/> → <c>Fail(Failed, "A2A 错误 &lt;code&gt;：&lt;message&gt;")</c>.
    /// Cancellation by the caller is not caught.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var input = arguments.GetRequiredString("input");
        if (_parentContext.Depth + 1 > _maxDepth)
        {
            return ToolResult.Fail(ToolErrorKind.Blocked, $"超过最大嵌套深度 {_maxDepth}");
        }

        RemoteRun run;
        try
        {
            run = await _agent.ExecuteAsync(_parentContext.WithInput(input), cancellationToken);
        }
        catch (TimeoutException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Transient, $"远程调用超时：{exception.Message}");
        }
        catch (TaskCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            return ToolResult.Fail(ToolErrorKind.Transient, $"远程调用超时：{exception.Message}");
        }
        catch (HttpRequestException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Transient, $"连不上远程智能体：{exception.Message}");
        }
        catch (A2aException exception)
        {
            return ToolResult.Fail(ToolErrorKind.Failed, $"A2A 错误 {exception.Code}：{exception.Message}");
        }

        var state = run.Task.Status.State;
        return state switch
        {
            A2aTaskState.Completed => ToolResult.Ok(run.Text),
            A2aTaskState.InputRequired => ToolResult.Fail(ToolErrorKind.Failed, $"远程智能体需要更多输入：{run.Text}"),
            A2aTaskState.AuthRequired => ToolResult.Fail(ToolErrorKind.Failed, $"远程智能体需要认证：{run.Text}"),
            _ => ToolResult.Fail(ToolErrorKind.Failed, string.IsNullOrEmpty(run.Text) ? $"远程任务 {state}" : run.Text)
        };
    }
}
