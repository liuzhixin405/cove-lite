using AgentDemo.Core.Models;

namespace AgentDemo.Core.Engine;

/// <summary>
/// Implements the Guardrails pattern: validate actions before execution to prevent harmful operations.
/// </summary>
public class Guardrails
{
    private readonly List<Func<AgentAction, GuardrailResult>> _checks = new();

    public Guardrails()
    {
        // Default guardrails
        _checks.Add(CheckPathTraversal);
        _checks.Add(CheckEmptyAction);
    }

    public void AddCheck(Func<AgentAction, GuardrailResult> check)
    {
        _checks.Add(check);
    }

    /// <summary>
    /// Validate an action against all guardrail checks.
    /// </summary>
    public GuardrailResult Validate(AgentAction action)
    {
        foreach (var check in _checks)
        {
            var result = check(action);
            if (!result.Passed)
                return result;
        }
        return new GuardrailResult { Passed = true };
    }

    /// <summary>
    /// Check input string against guardrails.
    /// </summary>
    public GuardrailResult CheckInput(string input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return new GuardrailResult
            {
                Passed = false,
                Reason = "Input is empty or whitespace."
            };
        }
        return new GuardrailResult { Passed = true };
    }

    /// <summary>
    /// Check output string against guardrails.
    /// </summary>
    public GuardrailResult CheckOutput(string output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return new GuardrailResult
            {
                Passed = false,
                Reason = "Output is empty or whitespace."
            };
        }
        return new GuardrailResult { Passed = true };
    }

    private static GuardrailResult CheckPathTraversal(AgentAction action)
    {
        if (action.Path != null && (action.Path.Contains("..") || action.Path.StartsWith("/")))
        {
            return new GuardrailResult
            {
                Passed = false,
                Reason = $"Path traversal detected: {action.Path}"
            };
        }
        return new GuardrailResult { Passed = true };
    }

    private static GuardrailResult CheckEmptyAction(AgentAction action)
    {
        if (string.IsNullOrWhiteSpace(action.Type))
        {
            return new GuardrailResult
            {
                Passed = false,
                Reason = "Action type is empty."
            };
        }
        return new GuardrailResult { Passed = true };
    }
}

public class GuardrailResult
{
    public bool Passed { get; init; }
    public string? Reason { get; init; }
}
