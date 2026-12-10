using AgentDemo.Core.Models;

namespace AgentDemo.Core.Engine;

/// <summary>
/// Implements the Reflect & Refine pattern: evaluate action results and decide whether to retry.
/// </summary>
public class Reflector
{
    private readonly int _maxRetries;

    public Reflector(int maxRetries = 2)
    {
        _maxRetries = maxRetries;
    }

    /// <summary>
    /// Evaluate whether an action result is acceptable.
    /// Returns a reflection verdict.
    /// </summary>
    public ReflectionResult Reflect(AgentAction action, ActionResult result, int attemptNumber)
    {
        if (result.Success)
        {
            return new ReflectionResult
            {
                IsAcceptable = true,
                Feedback = "Action succeeded.",
                ShouldRetry = false
            };
        }

        if (attemptNumber >= _maxRetries)
        {
            return new ReflectionResult
            {
                IsAcceptable = false,
                Feedback = $"Action failed after {attemptNumber} attempts: {result.Error}",
                ShouldRetry = false
            };
        }

        return new ReflectionResult
        {
            IsAcceptable = false,
            Feedback = $"Action failed (attempt {attemptNumber}): {result.Error}. Retrying...",
            ShouldRetry = true
        };
    }
}

public class ReflectionResult
{
    public bool IsAcceptable { get; init; }
    public string Feedback { get; init; } = string.Empty;
    public bool ShouldRetry { get; init; }
}
