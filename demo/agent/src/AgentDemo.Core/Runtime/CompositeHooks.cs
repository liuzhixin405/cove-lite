using AgentDemo.Core.Llm;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Runtime;

/// <summary>Runs several <see cref="IAgentHooks"/> as one, in the order given.</summary>
public sealed class CompositeHooks : IAgentHooks
{
    private readonly IReadOnlyList<IAgentHooks> _hooks;

    /// <summary>Creates the composite.</summary>
    public CompositeHooks(IReadOnlyList<IAgentHooks> hooks)
    {
        _hooks = hooks ?? throw new ArgumentNullException(nameof(hooks));
    }

    /// <summary>Each hook gets the request the one before it returned.</summary>
    public async Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        foreach (var hook in _hooks)
        {
            request = await hook.BeforeModelAsync(request, cancellationToken);
        }

        return request;
    }

    /// <summary>Every hook is called.</summary>
    public async Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken)
    {
        foreach (var hook in _hooks)
        {
            await hook.AfterModelAsync(response, cancellationToken);
        }
    }

    /// <summary>The first hook that returns a result decides; the hooks after it are not asked.</summary>
    public async Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken)
    {
        foreach (var hook in _hooks)
        {
            var result = await hook.BeforeToolAsync(call, context, cancellationToken);
            if (result != null)
            {
                return result;
            }
        }

        return null;
    }

    /// <summary>Each hook gets the result the one before it returned.</summary>
    public async Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken)
    {
        foreach (var hook in _hooks)
        {
            result = await hook.AfterToolAsync(call, result, cancellationToken);
        }

        return result;
    }
}
