using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Routing;

/// <summary>Where a routing decision came from (values of <see cref="RouteDecision.Source"/>).</summary>
public static class RouteSources
{
    /// <summary>A keyword rule matched.</summary>
    public const string Rule = "rule";

    /// <summary>The model chose one of the candidate routes.</summary>
    public const string Llm = "llm";

    /// <summary>Nothing matched, so the configured fallback route was used.</summary>
    public const string Fallback = "fallback";
}

/// <summary>The route chosen for one input.</summary>
/// <param name="Route">Name of the chosen route, for example <c>write</c>.</param>
/// <param name="Source">One of <see cref="RouteSources"/>.</param>
/// <param name="Reason">Human-readable explanation, for example which rule matched; may be <c>null</c>.</param>
public sealed record RouteDecision(string Route, string Source, string? Reason)
{
    /// <summary>The tokens the router used for this decision (a model router's call); zero for rules and fallbacks.</summary>
    public TokenUsage Usage { get; init; } = TokenUsage.Zero;
}

/// <summary>Chooses a route for a user input (chapter 2, routing).</summary>
public interface IRouter
{
    /// <summary>Returns the chosen route, or <c>null</c> when this router has no opinion.</summary>
    Task<RouteDecision?> RouteAsync(string input, CancellationToken cancellationToken);
}
