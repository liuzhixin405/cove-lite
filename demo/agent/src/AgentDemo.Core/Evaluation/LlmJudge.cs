using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Evaluation;

/// <summary>Lets a model score an answer against a rubric (chapter 19, LLM-as-a-Judge).</summary>
public sealed class LlmJudge
{
    private readonly IChatModel _model;
    private readonly string _rubric;

    /// <summary>Creates the judge. <paramref name="rubric"/> is the scoring rubric text; a blank one uses <see cref="DefaultRubric"/>.</summary>
    public LlmJudge(IChatModel model, string rubric)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _rubric = string.IsNullOrWhiteSpace(rubric) ? DefaultRubric : rubric;
    }

    /// <summary>The rubric used when none is given (the text of <c>prompts/judge_rubric.md</c>).</summary>
    public const string DefaultRubric =
        "按下面五项各打 1 到 5 分（5 最好），再给出总分 overall_score（1 到 5 的整数）：\n"
        + "1. 清晰度：表达是否清楚、有条理。\n"
        + "2. 准确性：事实和结论是否正确。\n"
        + "3. 完整性：是否回答了问题的全部要求。\n"
        + "4. 相关性：是否紧扣问题，没有离题。\n"
        + "5. 依据：给了参考资料时，是否只使用其中的内容。";

    /// <summary>
    /// Sends one request (<c>JsonMode</c>, temperature 0) with the single user message
    /// <c>你是评审员。请按评分标准评价回答。\n评分标准：\n&lt;rubric&gt;\n问题：\n&lt;question&gt;\n回答：\n&lt;answer&gt;\n</c>
    /// followed (only when <paramref name="reference"/> is not blank) by <c>参考答案：\n&lt;reference&gt;\n</c> and ending with
    /// <c>只输出 JSON：{"overall_score":1到5的整数,"rationale":"理由","detailed_feedback":["…"],"concerns":["…"],"recommended_action":"accept"|"revise"|"reject"}</c>.
    /// The reply is read with <c>JsonExtraction</c> (a code fence is fine). Returns the verdict, or <c>null</c> when the reply is empty or not
    /// JSON, is not an object, lacks one of the five fields, has an <c>overall_score</c> that is not a whole number from 1 to 5,
    /// a <c>rationale</c> that is not a string, <c>detailed_feedback</c> or <c>concerns</c> that are not arrays of strings, or a
    /// <c>recommended_action</c> other than <c>accept</c>, <c>revise</c>, <c>reject</c> (ignoring case; the verdict holds the lower-case text).
    /// A failing model call (<see cref="ModelCallException"/>) also gives <c>null</c>. Never throws for a bad reply; cancellation is passed on.
    /// </summary>
    public async Task<JudgeVerdict?> JudgeAsync(string question, string answer, string? reference, CancellationToken cancellationToken)
    {
        var message = BuildUserMessage(question, answer, reference);
        var request = new ChatRequest
        {
            Messages = [ChatMessage.User(message)],
            JsonMode = true,
            Temperature = 0
        };

        ChatResponse response;
        try
        {
            response = await _model.CompleteAsync(request, cancellationToken);
        }
        catch (ModelCallException)
        {
            return null;
        }

        if (!JsonExtraction.TryExtract(response.Content, out var node, out _) || node is not JsonObject jsonObject)
        {
            return null;
        }

        return ParseVerdict(jsonObject);
    }

    private string BuildUserMessage(string question, string answer, string? reference)
    {
        var message = "你是评审员。请按评分标准评价回答。\n评分标准：\n" + _rubric + "\n问题：\n" + question + "\n回答：\n" + answer + "\n";
        if (!string.IsNullOrWhiteSpace(reference))
        {
            message += "参考答案：\n" + reference + "\n";
        }
        message += "只输出 JSON：{\"overall_score\":1到5的整数,\"rationale\":\"理由\",\"detailed_feedback\":[\"…\"],\"concerns\":[\"…\"],\"recommended_action\":\"accept\"|\"revise\"|\"reject\"}";
        return message;
    }

    private static JudgeVerdict? ParseVerdict(JsonObject jsonObject)
    {
        if (jsonObject["overall_score"] is not JsonValue scoreValue || !scoreValue.TryGetValue<double>(out var rawScore))
        {
            return null;
        }

        if (rawScore != Math.Floor(rawScore) || rawScore < 1 || rawScore > 5)
        {
            return null;
        }

        if (jsonObject["rationale"] is not JsonValue rationaleValue || !rationaleValue.TryGetValue<string>(out var rationale))
        {
            return null;
        }

        if (jsonObject["detailed_feedback"] is not JsonArray feedbackArray || !TryExtractStringList(feedbackArray, out var detailedFeedback))
        {
            return null;
        }

        if (jsonObject["concerns"] is not JsonArray concernsArray || !TryExtractStringList(concernsArray, out var concerns))
        {
            return null;
        }

        if (jsonObject["recommended_action"] is not JsonValue actionValue || !actionValue.TryGetValue<string>(out var action))
        {
            return null;
        }

        var recommendedAction = action.ToLowerInvariant();
        if (recommendedAction is not ("accept" or "revise" or "reject"))
        {
            return null;
        }

        return new JudgeVerdict((int)rawScore, rationale, detailedFeedback, concerns, recommendedAction);
    }

    private static bool TryExtractStringList(JsonArray array, out IReadOnlyList<string> result)
    {
        var list = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue value || !value.TryGetValue<string>(out var text))
            {
                result = [];
                return false;
            }
            list.Add(text);
        }
        result = list;
        return true;
    }
}
