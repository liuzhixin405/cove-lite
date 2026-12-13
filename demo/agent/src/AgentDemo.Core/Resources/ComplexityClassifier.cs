using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Resources;

/// <summary>How hard a task is (chapter 16, dynamic model switching).</summary>
public enum TaskComplexity
{
    /// <summary>A lookup, a chat, a single simple step: the fast model is enough.</summary>
    Simple,

    /// <summary>Analysis, design or several steps of reasoning: use the strong model.</summary>
    Reasoning
}

/// <summary>Decides how hard a task is, by rules or with the help of a model.</summary>
public static class ComplexityClassifier
{
    /// <summary>Inputs longer than this many characters are <see cref="TaskComplexity.Reasoning"/>.</summary>
    public const int LongInputCharacters = 400;

    /// <summary>Words that make a task <see cref="TaskComplexity.Reasoning"/>.</summary>
    public static readonly IReadOnlyList<string> ReasoningKeywords =
    [
        "分析", "设计", "重构", "证明", "比较", "规划", "为什么",
        "analyze", "design", "refactor", "prove", "compare", "plan", "why"
    ];

    /// <summary>
    /// <see cref="TaskComplexity.Reasoning"/> when the input is longer than <see cref="LongInputCharacters"/> characters or
    /// contains one of <see cref="ReasoningKeywords"/> (ignoring case); otherwise <see cref="TaskComplexity.Simple"/>.
    /// A <c>null</c> or empty input is simple.
    /// </summary>
    public static TaskComplexity ClassifyByRules(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return TaskComplexity.Simple;
        }

        if (input.Length > LongInputCharacters)
        {
            return TaskComplexity.Reasoning;
        }

        foreach (var keyword in ReasoningKeywords)
        {
            if (input.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return TaskComplexity.Reasoning;
            }
        }

        return TaskComplexity.Simple;
    }

    /// <summary>
    /// With no model: the rules. With a model: one call (<c>JsonMode</c>, temperature 0) with the user message
    /// <c>判断下面的任务是 simple（简单查询、闲聊、单步操作）还是 reasoning（需要分析、设计、多步推理）。只输出 JSON：{"class":"simple"|"reasoning"}\n任务：&lt;input&gt;</c>.
    /// The reply's <c>class</c> (ignoring case) decides; a reply that cannot be read, has another value, or a failing call
    /// (<see cref="ModelCallException"/>) gives the result of the rules.
    /// </summary>
    public static async Task<TaskComplexity> ClassifyAsync(string? input, IChatModel? classifierModel, CancellationToken cancellationToken)
    {
        var rules = ClassifyByRules(input);
        if (classifierModel == null)
        {
            return rules;
        }

        var prompt = $"判断下面的任务是 simple（简单查询、闲聊、单步操作）还是 reasoning（需要分析、设计、多步推理）。只输出 JSON：{{\"class\":\"simple\"|\"reasoning\"}}\n任务：{input ?? string.Empty}";
        var request = new ChatRequest
        {
            Messages = [ChatMessage.User(prompt)],
            JsonMode = true,
            Temperature = 0
        };

        try
        {
            var response = await classifierModel.CompleteAsync(request, cancellationToken);
            if (JsonExtraction.TryExtract(response.Content, out var node, out _) && node is JsonObject reply)
            {
                var classNode = reply["class"];
                if (classNode is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var classValue))
                {
                    if (string.Equals(classValue, "simple", StringComparison.OrdinalIgnoreCase))
                    {
                        return TaskComplexity.Simple;
                    }
                    if (string.Equals(classValue, "reasoning", StringComparison.OrdinalIgnoreCase))
                    {
                        return TaskComplexity.Reasoning;
                    }
                }
            }
        }
        catch (ModelCallException)
        {
        }

        return rules;
    }
}
