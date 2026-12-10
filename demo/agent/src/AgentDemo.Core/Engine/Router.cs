using AgentDemo.Core.Models;

namespace AgentDemo.Core.Engine;

/// <summary>
/// Implements the Routing pattern: classify incoming tasks and select the appropriate handler.
/// </summary>
public class Router
{
    private readonly List<RouteRule> _rules = new();

    public void AddRule(string keyword, string route)
    {
        _rules.Add(new RouteRule(keyword, route));
    }

    /// <summary>
    /// Route a task to the appropriate handler based on keyword matching.
    /// Returns the route name or "default".
    /// </summary>
    public string Route(string task)
    {
        foreach (var rule in _rules)
        {
            if (task.Contains(rule.Keyword, StringComparison.OrdinalIgnoreCase))
                return rule.Route;
        }
        return "default";
    }

    private record RouteRule(string Keyword, string Route);
}
