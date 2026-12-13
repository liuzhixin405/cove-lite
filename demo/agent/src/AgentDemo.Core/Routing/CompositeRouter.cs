namespace AgentDemo.Core.Routing;

/// <summary>
/// Asks several routers in order (typically cheap keyword rules first, then the model) and returns the first
/// decision. When every router returns <c>null</c>, the fallback route is used.
/// </summary>
public sealed class CompositeRouter : IRouter
{
    private readonly IReadOnlyList<IRouter> _routers;
    private readonly string _fallbackRoute;

    /// <summary>Creates the router.</summary>
    /// <param name="routers">Routers to ask, in order.</param>
    /// <param name="fallbackRoute">Route used when no router decides.</param>
    public CompositeRouter(IReadOnlyList<IRouter> routers, string fallbackRoute)
    {
        ArgumentNullException.ThrowIfNull(routers);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackRoute);
        _routers = routers;
        _fallbackRoute = fallbackRoute;
    }

    /// <summary>Returns the first non-null decision, or the fallback route; never <c>null</c>.</summary>
    public async Task<RouteDecision?> RouteAsync(string input, CancellationToken cancellationToken)
    {
        foreach (IRouter router in _routers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RouteDecision? decision = await router.RouteAsync(input, cancellationToken);
            if (decision is not null)
            {
                return decision;
            }
        }

        return new RouteDecision(_fallbackRoute, RouteSources.Fallback, "没有路由器给出结果");
    }
}
