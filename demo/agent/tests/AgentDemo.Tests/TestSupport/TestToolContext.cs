using AgentDemo.Core.Agents;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Tools;

namespace AgentDemo.Tests.TestSupport;

/// <summary>Builds a <see cref="ToolContext"/> for tool tests.</summary>
public static class TestToolContext
{
    /// <summary>Creates a context whose workspace is <paramref name="workspace"/>.</summary>
    public static ToolContext Create(
        TempWorkspace workspace,
        IUserInteraction? user = null,
        ITraceSink? trace = null,
        SharedState? state = null) => new()
        {
            WorkspaceRoot = workspace.Root,
            Paths = new WorkspacePathResolver(workspace.Root),
            RunId = "test-run",
            State = state ?? new SharedState(),
            User = user ?? new FakeUserInteraction(),
            Trace = trace ?? NullTraceSink.Instance
        };

    /// <summary>Parses <paramref name="argumentsJson"/> and runs <paramref name="tool"/> against <paramref name="workspace"/>.</summary>
    public static Task<ToolResult> InvokeAsync(IAgentTool tool, TempWorkspace workspace, string argumentsJson) =>
        tool.InvokeAsync(ToolArguments.Parse(argumentsJson), Create(workspace), CancellationToken.None);
}
