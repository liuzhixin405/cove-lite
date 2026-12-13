namespace AgentDemo.Core.Resilience;

/// <summary>
/// Remembers tool calls that failed in this run so the agent does not repeat the same useless call (chapter 12).
/// A call is identified by its tool name and canonical arguments JSON (exact, case-sensitive comparison).
/// </summary>
public sealed class FailedCallLedger
{
    private readonly Dictionary<(string ToolName, string CanonicalArguments), string> _failures = new();

    /// <summary>Whether this exact call failed before.</summary>
    public bool HasFailedBefore(string toolName, string canonicalArgumentsJson) =>
        _failures.ContainsKey((toolName, canonicalArgumentsJson));

    /// <summary>Records a failure; a later failure of the same call replaces the stored error.</summary>
    public void RecordFailure(string toolName, string canonicalArgumentsJson, string error)
    {
        _failures[(toolName, canonicalArgumentsJson)] = error;
    }

    /// <summary>The stored error of this call, or <c>null</c> when it has not failed.</summary>
    public string? GetPreviousError(string toolName, string canonicalArgumentsJson) =>
        _failures.TryGetValue((toolName, canonicalArgumentsJson), out var error) ? error : null;
}
