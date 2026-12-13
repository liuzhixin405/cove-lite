using AgentDemo.Core.Llm;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// A chat model that returns pre-written replies in order and records every request it receives.
/// Running out of replies throws, which makes a test fail loudly instead of hanging.
/// </summary>
public sealed class ScriptedChatModel : IChatModel
{
    private readonly object _gate = new();
    private readonly Queue<Func<ChatRequest, ChatResponse>> _script = new();
    private readonly List<ChatRequest> _requests = [];

    /// <summary>Creates a model with the given replies.</summary>
    public ScriptedChatModel(params Func<ChatRequest, ChatResponse>[] replies)
    {
        foreach (var reply in replies)
        {
            _script.Enqueue(reply);
        }
    }

    /// <inheritdoc />
    public string Name { get; init; } = "scripted";

    /// <summary>All requests received so far, in order.</summary>
    public IReadOnlyList<ChatRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>Adds a reply at the end of the script.</summary>
    public ScriptedChatModel Then(Func<ChatRequest, ChatResponse> reply)
    {
        lock (_gate)
        {
            _script.Enqueue(reply);
        }

        return this;
    }

    /// <inheritdoc />
    public Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        Func<ChatRequest, ChatResponse> next;
        lock (_gate)
        {
            _requests.Add(request);
            if (_script.Count == 0)
            {
                throw new InvalidOperationException("回放脚本已用完");
            }

            next = _script.Dequeue();
        }

        return Task.FromResult(next(request));
    }

    /// <summary>A plain text reply.</summary>
    public static Func<ChatRequest, ChatResponse> Text(string content, TokenUsage? usage = null) =>
        _ => new ChatResponse { Content = content, Usage = usage ?? TokenUsage.Zero, FinishReason = "stop" };

    /// <summary>A reply with one tool call.</summary>
    public static Func<ChatRequest, ChatResponse> CallTool(string name, string argumentsJson, string id = "call_1") =>
        CallTools((name, argumentsJson, id));

    /// <summary>A reply with several tool calls.</summary>
    public static Func<ChatRequest, ChatResponse> CallTools(params (string Name, string ArgumentsJson, string Id)[] calls) =>
        _ => new ChatResponse
        {
            ToolCalls = calls.Select(call => new ToolCall(call.Id, call.Name, call.ArgumentsJson)).ToArray(),
            FinishReason = "tool_calls"
        };

    /// <summary>A reply that throws a model-call failure with the given HTTP status code.</summary>
    public static Func<ChatRequest, ChatResponse> Fail(int statusCode) =>
        _ => throw new ModelCallException($"HTTP {statusCode}", statusCode);

    /// <summary>A reply computed from the request (for example to echo part of the prompt).</summary>
    public static Func<ChatRequest, ChatResponse> Compute(Func<ChatRequest, string> content) =>
        request => new ChatResponse { Content = content(request) };
}
