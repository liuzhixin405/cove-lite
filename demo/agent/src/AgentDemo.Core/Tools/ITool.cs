namespace AgentDemo.Core.Tools;

/// <summary>
/// The interface of the tools of the first version of the demo (read, write, edit, search, note). The agent uses them through
/// <see cref="LegacyToolAdapter"/>, which checks the paths and maps the tool arguments to an <see cref="Models.AgentAction"/>.
/// </summary>
public interface ITool
{
    /// <summary>The action type this tool handles.</summary>
    string ActionType { get; }

    /// <summary>Executes the tool with the given action; failures are returned as a result, not thrown.</summary>
    Task<Models.ActionResult> ExecuteAsync(Models.AgentAction action, CancellationToken cancellationToken = default);

    /// <summary>Validates the action parameters before execution.</summary>
    bool Validate(Models.AgentAction action);
}
