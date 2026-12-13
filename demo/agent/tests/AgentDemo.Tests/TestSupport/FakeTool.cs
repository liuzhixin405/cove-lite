using System.Text.Json.Nodes;
using AgentDemo.Core.Tools;

namespace AgentDemo.Tests.TestSupport;

/// <summary>A tool with configurable name and behaviour for tests.</summary>
public sealed class FakeTool : IAgentTool
{
    private readonly Func<ToolArguments, ToolResult> _behaviour;

    /// <summary>Creates a tool; by default it returns <c>ok</c> and takes a required <c>path</c> string.</summary>
    public FakeTool(
        string name,
        ToolRisk risk = ToolRisk.ReadOnly,
        JsonObject? parametersSchema = null,
        Func<ToolArguments, ToolResult>? behaviour = null,
        string? description = null)
    {
        Name = name;
        Risk = risk;
        Description = description ?? $"Fake tool {name}";
        ParametersSchema = parametersSchema ?? JsonNode.Parse(
            """{"type":"object","properties":{"path":{"type":"string","description":"file path"}},"required":["path"]}""")!.AsObject();
        _behaviour = behaviour ?? (_ => ToolResult.Ok("ok"));
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; }

    /// <inheritdoc />
    public ToolRisk Risk { get; }

    /// <summary>Number of times <see cref="InvokeAsync"/> ran.</summary>
    public int InvocationCount { get; private set; }

    /// <inheritdoc />
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        InvocationCount++;
        return Task.FromResult(_behaviour(arguments));
    }
}
