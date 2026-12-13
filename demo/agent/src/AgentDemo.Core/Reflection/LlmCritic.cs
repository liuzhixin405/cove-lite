using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Reflection;

/// <summary>
/// A critic played by the model under a reviewer role (chapter 4). It asks for a JSON verdict
/// <c>{"approved": bool, "issues": [string], "reasoning": string}</c>; a reply that cannot be read counts as not approved (with the
/// issue <see cref="TruncatedIssue"/> when the reply stopped at the output limit).
/// </summary>
public sealed class LlmCritic : ICritic
{
    private const string JsonFormatInstruction =
        "请对照任务评审下面的草稿。只输出一个 JSON 对象：{\"approved\": true 或 false, \"issues\": [\"问题1\", \"问题2\"], \"reasoning\": \"理由\"}。没有问题时 issues 为空数组。字符串里要引用文字时用「」，不要用英文双引号。";

    private const string UnreadableIssue = "评审结果无法解析";

    /// <summary>The issue when the reply stopped at the output limit (a thinking model can spend most of it on thinking).</summary>
    public const string TruncatedIssue = "评审结果被截断（回复达到了输出上限，可以调大该模型档案的 MaxTokens）";

    private readonly IChatModel _model;
    private readonly string _criticRolePrompt;

    /// <summary>Creates the critic.</summary>
    /// <param name="model">Model that plays the critic.</param>
    /// <param name="criticRolePrompt">The reviewer role, for example <c>你是一名资深软件工程师，负责代码审查</c>.</param>
    public LlmCritic(IChatModel model, string criticRolePrompt)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(criticRolePrompt);
        _model = model;
        _criticRolePrompt = criticRolePrompt;
    }

    /// <inheritdoc />
    public async Task<CritiqueResult> CritiqueAsync(string task, string draft, CancellationToken cancellationToken)
    {
        var systemPrompt = _criticRolePrompt + "\n\n" + JsonFormatInstruction;
        var userMessage = $"任务：\n{task}\n\n草稿：\n{draft}";

        var request = new ChatRequest
        {
            Messages = [ChatMessage.System(systemPrompt), ChatMessage.User(userMessage)],
            JsonMode = true,
            Temperature = 0
        };

        var response = await _model.CompleteAsync(request, cancellationToken);
        var critique = ParseCritique(response.Content);
        var wasCutOff = response.FinishReason == "length";
        if (wasCutOff && critique.Issues.SequenceEqual([UnreadableIssue]))
        {
            return new CritiqueResult(false, [TruncatedIssue], response.Content);
        }

        return critique;
    }

    private static CritiqueResult Unreadable(string reply)
    {
        return new CritiqueResult(false, [UnreadableIssue], reply);
    }

    private static CritiqueResult ParseCritique(string content)
    {
        if (!JsonExtraction.TryExtract(content, out var node, out _) || node is not JsonObject verdict)
        {
            return Unreadable(content);
        }

        if (!TryReadVerdict(verdict, out var approved, out var issues, out var reasoning))
        {
            return Unreadable(content);
        }

        // 评审者自相矛盾时，以问题为准
        if (approved && issues.Count > 0)
        {
            approved = false;
        }

        return new CritiqueResult(approved, issues, reasoning);
    }

    private static bool TryReadVerdict(JsonObject verdict, out bool approved, out List<string> issues, out string? reasoning)
    {
        approved = false;
        issues = [];
        reasoning = null;

        if (!TryReadApproved(verdict, out approved))
        {
            return false;
        }

        if (!TryReadIssues(verdict, out issues))
        {
            return false;
        }

        if (!TryReadReasoning(verdict, out reasoning))
        {
            return false;
        }

        return true;
    }

    private static bool TryReadApproved(JsonObject verdict, out bool approved)
    {
        approved = false;
        if (!verdict.TryGetPropertyValue("approved", out var approvedNode) || approvedNode is not JsonValue approvedValue)
        {
            return false;
        }

        return approvedValue.TryGetValue<bool>(out approved);
    }

    private static bool TryReadIssues(JsonObject verdict, out List<string> issues)
    {
        issues = [];
        if (!verdict.TryGetPropertyValue("issues", out var issuesNode) || issuesNode is null)
        {
            return true;
        }

        if (issuesNode is not JsonArray issuesArray)
        {
            return false;
        }

        foreach (var item in issuesArray)
        {
            if (item is not JsonValue issueValue || !issueValue.TryGetValue<string>(out var issueText))
            {
                return false;
            }

            var trimmed = issueText.Trim();
            if (trimmed.Length > 0)
            {
                issues.Add(trimmed);
            }
        }

        return true;
    }

    private static bool TryReadReasoning(JsonObject verdict, out string? reasoning)
    {
        reasoning = null;
        if (!verdict.TryGetPropertyValue("reasoning", out var reasoningNode) || reasoningNode is null)
        {
            return true;
        }

        if (reasoningNode is not JsonValue reasoningValue || !reasoningValue.TryGetValue<string>(out reasoning))
        {
            return false;
        }

        return true;
    }
}
