using AgentDemo.Core.Agents;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Observability;

namespace AgentDemo.Core.Tools;

/// <summary>Everything a tool may use while it runs.</summary>
public sealed class ToolContext
{
    /// <summary>Absolute path of the workspace root.</summary>
    public required string WorkspaceRoot { get; init; }

    /// <summary>Resolves and validates paths against the workspace sandbox.</summary>
    public required WorkspacePathResolver Paths { get; init; }

    /// <summary>Identifier of the current run.</summary>
    public required string RunId { get; init; }

    /// <summary>State shared by the agents of the run.</summary>
    public required SharedState State { get; init; }

    /// <summary>Channel to the user (questions, approvals).</summary>
    public required IUserInteraction User { get; init; }

    /// <summary>Where trace events are written.</summary>
    public required ITraceSink Trace { get; init; }

    /// <summary>
    /// Directory for runtime data: the configured data directory (<c>Memory.DataDirectoryName</c>) inside the workspace;
    /// <c>&lt;workspace&gt;/.agent</c> when it is not set.
    /// </summary>
    public string DataDirectory
    {
        get => _dataDirectory ?? Path.Combine(WorkspaceRoot, DefaultDataDirectoryName);
        init => _dataDirectory = value;
    }

    /// <summary>The name of the data directory when none is configured.</summary>
    public const string DefaultDataDirectoryName = ".agent";

    private readonly string? _dataDirectory;
}
