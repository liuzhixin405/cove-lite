using System.Text.Json.Nodes;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Agents;

/// <summary>
/// Lets a model call an agent like a tool (chapter 7, "agent as a tool"; ADK AgentTool; chapter 5, delegation is a tool call).
/// The sub-agent gets only the <c>input</c> text; its output is the tool result.
/// </summary>
public sealed class AgentAsTool : IAgentTool
{
    private readonly IAgent agent;
    private readonly AgentContext parentContext;
    private readonly int maxDepth;
    private readonly string name;
    private readonly JsonObject parametersSchema;

    /// <summary>Creates the tool.</summary>
    /// <param name="agent">The agent to call.</param>
    /// <param name="parentContext">The context of the agent that owns the tool; its state, trace and depth are inherited.</param>
    /// <param name="maxDepth">Largest nesting depth of agents (see <see cref="AgentContext.Depth"/>).</param>
    public AgentAsTool(IAgent agent, AgentContext parentContext, int maxDepth)
    {
        ArgumentNullException.ThrowIfNull(agent);
        ArgumentNullException.ThrowIfNull(parentContext);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxDepth, 1);

        this.agent = agent;
        this.parentContext = parentContext;
        this.maxDepth = maxDepth;
        this.name = SanitizeName(agent.Name);
        this.parametersSchema = JsonNode.Parse("""{"type":"object","properties":{"input":{"type":"string","description":"交给这个智能体的任务"}},"required":["input"]}""")!.AsObject();
    }

    /// <summary>The name in lower case with every character outside <c>[a-z0-9_]</c> replaced by <c>_</c> (card L-34).</summary>
    private static string SanitizeName(string agentName)
    {
        var builder = new System.Text.StringBuilder();
        foreach (var character in agentName.ToLowerInvariant())
        {
            var isAllowed = character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_';
            builder.Append(isAllowed ? character : '_');
        }

        return builder.ToString();
    }

    /// <summary>The agent's name in lower case with every character outside <c>[a-z0-9_]</c> replaced by <c>_</c>.</summary>
    public string Name => name;

    /// <summary>The description of the agent.</summary>
    public string Description => agent.Description;

    /// <summary>One required string parameter, <c>input</c>.</summary>
    public JsonObject ParametersSchema => parametersSchema;

    /// <summary>Always <see cref="ToolRisk.External"/>: a sub-agent may do anything its own tools allow.</summary>
    public ToolRisk Risk => ToolRisk.External;

    /// <summary>
    /// Runs the agent with <c>parentContext.WithInput(input)</c>. When <c>parentContext.Depth + 1 &gt; maxDepth</c> the agent
    /// is not run and the result is <c>Fail(Blocked, "超过最大嵌套深度 &lt;maxDepth&gt;")</c>. A failed agent gives
    /// <c>Fail(Failed, &lt;its error, or its output when it has no error&gt;)</c>; success gives <c>Ok(&lt;its output&gt;)</c>.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var input = arguments.GetRequiredString("input");

        if (parentContext.Depth + 1 > maxDepth)
        {
            return ToolResult.Fail(ToolErrorKind.Blocked, $"超过最大嵌套深度 {maxDepth}") with { Output = $"超过最大嵌套深度 {maxDepth}" };
        }

        var outcome = await agent.RunAsync(parentContext.WithInput(input), cancellationToken);
        return outcome.Success
            ? ToolResult.Ok(outcome.Output)
            : ToolResult.Fail(ToolErrorKind.Failed, outcome.Error ?? outcome.Output) with { Output = outcome.Error ?? outcome.Output };
    }
}
