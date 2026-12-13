using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools;

/// <summary>How dangerous a tool is. Drives the approval policy.</summary>
public enum ToolRisk
{
    /// <summary>Only reads data.</summary>
    ReadOnly,

    /// <summary>Changes files in the workspace.</summary>
    Write,

    /// <summary>Runs a process.</summary>
    Execute,

    /// <summary>Talks to something outside the workspace (remote agent, MCP server).</summary>
    External
}

/// <summary>A tool the agent can call (function, command, remote agent, ...).</summary>
public interface IAgentTool
{
    /// <summary>Tool name; only <c>[a-z0-9_]</c>, at most 64 characters.</summary>
    string Name { get; }

    /// <summary>What the tool does and when to use it (shown to the model).</summary>
    string Description { get; }

    /// <summary>JSON Schema subset of the arguments: type, properties, required, enum, description, items.</summary>
    JsonObject ParametersSchema { get; }

    /// <summary>Risk class of the tool.</summary>
    ToolRisk Risk { get; }

    /// <summary>Runs the tool. Arguments are already validated against <see cref="ParametersSchema"/>.</summary>
    Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken);
}
