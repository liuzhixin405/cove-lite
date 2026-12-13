using AgentDemo.Core.Tools;

namespace AgentDemo.Cli.Commands;

/// <summary>
/// The tools this agent offers to callers outside it: the clients of <c>mcp serve</c> and the remote agents of <c>a2a serve</c>.
/// Only read-only tools, and not all of them (<see cref="NotOffered"/>).
/// </summary>
internal static class RemoteCallerTools
{
    /// <summary>The names of read-only tools that are still not offered.</summary>
    /// <remarks>
    /// <c>ask_user</c> and <c>escalate</c> need the person at the keyboard, but a remote caller is not that person (and for
    /// <c>mcp serve</c> standard input is the protocol channel); <c>recall_memory</c> would hand the local user's long-term
    /// memories to any caller; <c>exit_loop</c> only means something to a loop of this agent's own team.
    /// </remarks>
    public static readonly IReadOnlySet<string> NotOffered = new HashSet<string>(StringComparer.Ordinal)
    {
        "ask_user", "escalate", "recall_memory", "exit_loop"
    };

    /// <summary>The registered tools a remote caller may use, in registration order.</summary>
    public static IReadOnlyList<IAgentTool> Select(AgentToolRegistry registry)
    {
        return registry.All
            .Where(tool => tool.Risk == ToolRisk.ReadOnly && !NotOffered.Contains(tool.Name))
            .ToList();
    }
}
