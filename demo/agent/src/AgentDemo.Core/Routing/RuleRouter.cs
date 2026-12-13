using System.Text.RegularExpressions;

namespace AgentDemo.Core.Routing;

/// <summary>
/// Routes by regular-expression rules, checked in the order given. Patterns ignore case; a pattern that takes
/// longer than <see cref="MatchTimeout"/> on an input counts as not matched.
/// </summary>
public sealed class RuleRouter : IRouter
{
    /// <summary>How long one pattern may run on one input before it counts as not matched.</summary>
    public static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private readonly List<(Regex Matcher, string Pattern, string Route)> _rules = [];

    /// <summary>Creates the router; an invalid pattern throws <see cref="ArgumentException"/>.</summary>
    /// <param name="rules">Pairs of a regular expression and the route it selects, in priority order.</param>
    public RuleRouter(IEnumerable<(string Pattern, string Route)> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);

        foreach (var (pattern, route) in rules)
        {
            _rules.Add((new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, MatchTimeout), pattern, route));
        }
    }

    /// <summary>
    /// Returns the route of the first matching rule with <see cref="RouteSources.Rule"/> as source and
    /// <c>命中规则：&lt;pattern&gt;</c> as reason, or <c>null</c> when no rule matches.
    /// </summary>
    public Task<RouteDecision?> RouteAsync(string input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (var (matcher, pattern, route) in _rules)
        {
            try
            {
                if (matcher.IsMatch(input))
                {
                    return Task.FromResult<RouteDecision?>(new RouteDecision(route, RouteSources.Rule, $"命中规则：{pattern}"));
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Treat timeout as not matched, continue to next rule.
            }
        }

        return Task.FromResult<RouteDecision?>(null);
    }
}
