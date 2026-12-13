using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;

namespace AgentDemo.Core.Exploration;

/// <summary>Lets a model decide which of two ideas is better (the comparison of the Elo tournament, chapter 21).</summary>
public static class LlmIdeaComparer
{
    /// <summary>The score of a comparison that the model could not decide.</summary>
    public const double TieScore = 0.5;

    /// <summary>
    /// A comparison function for <see cref="EloRanker.RunTournamentAsync"/>: the model gets both ideas and answers <c>{"winner":"A"}</c>, <c>{"winner":"B"}</c> or
    /// <c>{"winner":"tie"}</c> (JSON mode, temperature 0). A answers gives 1, B gives 0, everything else - a tie, a reply that is no valid JSON after the
    /// retries of <see cref="StructuredOutputRunner"/> - gives <see cref="TieScore"/>, so one bad reply does not stop the tournament.
    /// </summary>
    public static Func<Idea, Idea, CancellationToken, Task<double>> Create(IChatModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        var runner = new StructuredOutputRunner(model);
        return async (first, second, cancellationToken) =>
        {
            var messages = new[]
            {
                ChatMessage.System("你是研究评审，比较两个想法哪个更值得做：看新颖性、正确性、可行性。"),
                ChatMessage.User(
                    $"想法 A：{first.Text}\n\n想法 B：{second.Text}\n\n只输出 JSON：{{\"winner\":\"A\"}}、{{\"winner\":\"B\"}} 或 {{\"winner\":\"tie\"}}。")
            };
            try
            {
                var reply = await runner.RunAsync<Verdict>(
                    messages,
                    parsed => parsed.Winner?.Trim().ToUpperInvariant() is "A" or "B" or "TIE" ? [] : ["winner 必须是 A、B 或 tie"],
                    cancellationToken);
                return reply.Winner!.Trim().ToUpperInvariant() switch
                {
                    "A" => 1,
                    "B" => 0,
                    _ => TieScore
                };
            }
            catch (StructuredOutputException)
            {
                return TieScore;
            }
        };
    }

    private sealed record Verdict(string? Winner);
}
