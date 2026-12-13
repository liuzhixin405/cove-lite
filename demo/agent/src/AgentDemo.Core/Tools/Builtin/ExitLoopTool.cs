using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>
/// Ends the loop that the calling agent runs in (<c>LoopAgent</c>, ADK's <c>exit_loop</c>): a critic in a write-and-review loop
/// calls it when the draft is good enough. Unlike <c>escalate</c> it does not hand anything to a person: after a successful call
/// the runtime ends the run as completed with the stop reason <see cref="StopReason"/> and the call's <c>summary</c> as final
/// answer (<see cref="AnswerWithoutSummary"/> without one), and <c>LlmAgent</c> turns that into <c>Escalate = true</c>, which
/// stops the enclosing loop successfully. The tool itself changes nothing, so parallel branches sharing a state cannot end each other.
/// </summary>
public sealed class ExitLoopTool : IAgentTool
{
    /// <summary>The stop reason of a run that this tool ended.</summary>
    public const string StopReason = "exit_loop";

    /// <summary>The final answer of a run that called the tool without a summary.</summary>
    public const string AnswerWithoutSummary = "（循环已结束）";

    /// <inheritdoc />
    public string Name => "exit_loop";

    /// <inheritdoc />
    public string Description =>
        "Ends the loop you are working in when its work is done (for example: the draft needs no more changes). Not for asking a human: use escalate for that.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "summary":{"type":"string","description":"optional: why the loop can stop"}}}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <summary>Returns <c>Ok("循环会在这一轮结束后停止")</c>; the runtime ends the run when it sees the successful call.</summary>
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        return Task.FromResult(ToolResult.Ok("循环会在这一轮结束后停止"));
    }
}
