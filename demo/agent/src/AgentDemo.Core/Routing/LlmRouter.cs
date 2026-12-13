using System.Text.RegularExpressions;
using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Routing;

/// <summary>
/// Asks the model to pick one of the candidate routes. Replies that name no candidate, and failed model calls,
/// give the fallback route.
/// </summary>
public sealed class LlmRouter : IRouter
{
    private static readonly Regex ThinkingBlockRegex = new(@"<think>.*?</think>", RegexOptions.Singleline, TimeSpan.FromSeconds(1));
    private static readonly char[] TrimChars = ['"', '\'', '`', '\u201c', '\u201d', '\u2018', '\u2019', '.', '\u3002'];

    private readonly IChatModel _model;
    private readonly IReadOnlyDictionary<string, string> _routeDescriptions;
    private readonly string _fallbackRoute;

    /// <summary>Creates the router.</summary>
    /// <param name="model">Model that chooses the route.</param>
    /// <param name="routeDescriptions">Candidate route names and what each is for, in the order shown to the model.</param>
    /// <param name="fallbackRoute">Route used when the reply names no candidate.</param>
    public LlmRouter(IChatModel model, IReadOnlyDictionary<string, string> routeDescriptions, string fallbackRoute)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(routeDescriptions);
        ArgumentException.ThrowIfNullOrWhiteSpace(fallbackRoute);
        if (routeDescriptions.Count == 0)
        {
            throw new ArgumentException("Route descriptions must not be empty.", nameof(routeDescriptions));
        }

        _model = model;
        _routeDescriptions = routeDescriptions;
        _fallbackRoute = fallbackRoute;
    }

    /// <summary>
    /// Returns the candidate the model named (source <see cref="RouteSources.Llm"/>) or the fallback route
    /// (source <see cref="RouteSources.Fallback"/>); never <c>null</c>.
    /// </summary>
    public async Task<RouteDecision?> RouteAsync(string input, CancellationToken cancellationToken)
    {
        var systemPrompt = BuildSystemPrompt();
        var request = new ChatRequest
        {
            Messages = [ChatMessage.System(systemPrompt), ChatMessage.User(input)],
            Temperature = 0
        };

        ChatResponse response;
        try
        {
            response = await _model.CompleteAsync(request, cancellationToken);
        }
        catch (ModelCallException exception)
        {
            return new RouteDecision(_fallbackRoute, RouteSources.Fallback, $"模型调用失败：{exception.Message}");
        }

        var normalized = NormalizeReply(response.Content);

        // 候选名与回复比较时忽略大小写，返回配置里的原始写法
        foreach (var (name, _) in _routeDescriptions)
        {
            if (string.Equals(normalized, name, StringComparison.OrdinalIgnoreCase))
            {
                return new RouteDecision(name, RouteSources.Llm, null) { Usage = response.Usage };
            }
        }

        return new RouteDecision(_fallbackRoute, RouteSources.Fallback, $"模型回复不在候选中：{normalized}") { Usage = response.Usage };
    }

    private string BuildSystemPrompt()
    {
        var lines = new List<string>
        {
            "请判断用户的请求属于哪一类，只输出一个路由名，不要输出别的内容。",
            "可选的路由："
        };
        foreach (var (name, description) in _routeDescriptions)
        {
            lines.Add($"- {name}：{description}");
        }

        return string.Join('\n', lines);
    }

    private static string NormalizeReply(string content)
    {
        var result = ThinkingBlockRegex.Replace(content, "");
        result = result.Trim();
        result = result.Trim(TrimChars);
        result = result.Trim();
        return result.ToLowerInvariant();
    }
}
