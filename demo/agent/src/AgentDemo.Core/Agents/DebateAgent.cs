using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Agents;

/// <summary>
/// Several debaters argue a question over a number of rounds and a judge weighs the arguments (chapter 7, debate and
/// consensus; chapter 17, chain of debates). Every debater and the judge is a model.
/// </summary>
public sealed class DebateAgent : IAgent
{
    /// <summary>The state key that holds the whole transcript.</summary>
    public const string TranscriptStateKey = "debate:transcript";

    /// <summary>What the transcript shows for a debater whose model call failed.</summary>
    public const string FailedStatement = "（发言失败）";

    private readonly string name;
    private readonly string description;
    private readonly (string DebaterName, IChatModel Model, string Stance)[] debaters;
    private readonly IChatModel judge;
    private readonly int rounds;

    /// <summary>Creates the agent; fewer than 2 debaters throws <see cref="ArgumentException"/>, fewer than 1 round <see cref="ArgumentOutOfRangeException"/>.</summary>
    /// <param name="name">Unique name (not blank).</param>
    /// <param name="description">What the agent does (not blank).</param>
    /// <param name="debaters">Each debater: name (unique), model and the stance it must defend.</param>
    /// <param name="judge">The model that gives the conclusion.</param>
    /// <param name="rounds">Number of rounds.</param>
    public DebateAgent(
        string name,
        string description,
        IReadOnlyList<(string DebaterName, IChatModel Model, string Stance)> debaters,
        IChatModel judge,
        int rounds)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Name must not be blank.", nameof(name));
        }
        if (string.IsNullOrWhiteSpace(description))
        {
            throw new ArgumentException("Description must not be blank.", nameof(description));
        }
        if (debaters is null)
        {
            throw new ArgumentNullException(nameof(debaters));
        }
        if (judge is null)
        {
            throw new ArgumentNullException(nameof(judge));
        }
        if (debaters.Count < 2)
        {
            throw new ArgumentException("At least 2 debaters are required.", nameof(debaters));
        }
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (debaterName, _, _) in debaters)
        {
            if (string.IsNullOrWhiteSpace(debaterName) || !seen.Add(debaterName))
            {
                throw new ArgumentException("Debater names must be non-blank and unique.", nameof(debaters));
            }
        }
        if (rounds < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(rounds), "Rounds must be at least 1.");
        }
        this.name = name;
        this.description = description;
        this.debaters = debaters.ToArray();
        this.judge = judge;
        this.rounds = rounds;
    }

    /// <inheritdoc />
    public string Name => name;

    /// <inheritdoc />
    public string Description => description;

    /// <summary>
    /// Runs the debate. In each round every debater in turn gets one user message: round 1
    /// <c>问题：&lt;input&gt;\n你的立场：&lt;stance&gt;\n请陈述你的论点。</c>; round k ≥ 2
    /// <c>问题：&lt;input&gt;\n你的立场：&lt;stance&gt;\n其他辩手上一轮的发言：\n[&lt;名字&gt;] &lt;发言&gt;（每个其他辩手一行）\n请回应并完善你的论点。</c>
    /// A debater whose call fails (<see cref="ModelCallException"/>) speaks <see cref="FailedStatement"/> and the debate goes
    /// on. Every statement is added to the transcript as a line <c>[第 k 轮][&lt;名字&gt;] &lt;发言&gt;</c>; the lines joined with
    /// <c>\n</c> are stored in the shared state under <see cref="TranscriptStateKey"/>. The judge gets one user message:
    /// <c>问题：&lt;input&gt;\n以下是全部辩论发言：\n&lt;transcript&gt;\n请综合各方论点，指出最有力的论证和仍存在的分歧，给出结论。</c>;
    /// the output of the agent is the judge's reply. A failing judge call gives <c>Success = false</c>,
    /// <c>Error = "裁判调用失败：&lt;message&gt;"</c>. Tokens of all calls are added up.
    /// </summary>
    public async Task<AgentOutcome> RunAsync(AgentContext context, CancellationToken cancellationToken)
    {
        var transcript = new List<string>();
        var statementsOfPreviousRound = new List<(string Name, string Statement)>();
        var usage = new TokenUsage(0, 0);

        for (var round = 1; round <= rounds; round++)
        {
            var current = new List<(string Name, string Statement)>();
            foreach (var (debaterName, model, stance) in debaters)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var prompt = BuildDebaterPrompt(context.Input, stance, round, debaterName, statementsOfPreviousRound);
                var (statement, callUsage) = await CallDebaterAsync(model, prompt, cancellationToken);
                usage = Add(usage, callUsage);
                current.Add((debaterName, statement));
                transcript.Add($"[第 {round} 轮][{debaterName}] {statement}");
            }
            statementsOfPreviousRound = current;
        }

        var transcriptText = string.Join("\n", transcript);
        context.State.Set(TranscriptStateKey, transcriptText);

        cancellationToken.ThrowIfCancellationRequested();
        var judgePrompt = $"问题：{context.Input}\n以下是全部辩论发言：\n{transcriptText}\n请综合各方论点，指出最有力的论证和仍存在的分歧，给出结论。";
        try
        {
            var response = await judge.CompleteAsync(new ChatRequest { Messages = [ChatMessage.User(judgePrompt)] }, cancellationToken);
            usage = Add(usage, response.Usage);
            return new AgentOutcome(true, response.Content) { Usage = usage };
        }
        catch (ModelCallException exception)
        {
            return new AgentOutcome(false, "") { Error = $"裁判调用失败：{exception.Message}", Usage = usage };
        }
    }

    private static string BuildDebaterPrompt(string input, string stance, int round, string debaterName, List<(string Name, string Statement)> statementsOfPreviousRound)
    {
        if (round == 1)
        {
            return $"问题：{input}\n你的立场：{stance}\n请陈述你的论点。";
        }
        var others = statementsOfPreviousRound
            .Where(statement => statement.Name != debaterName)
            .Select(statement => $"[{statement.Name}] {statement.Statement}");
        return $"问题：{input}\n你的立场：{stance}\n其他辩手上一轮的发言：\n{string.Join("\n", others)}\n请回应并完善你的论点。";
    }

    private static async Task<(string Statement, TokenUsage Usage)> CallDebaterAsync(IChatModel model, string prompt, CancellationToken cancellationToken)
    {
        try
        {
            var response = await model.CompleteAsync(new ChatRequest { Messages = [ChatMessage.User(prompt)] }, cancellationToken);
            return (response.Content, response.Usage);
        }
        catch (ModelCallException)
        {
            return (FailedStatement, new TokenUsage(0, 0));
        }
    }

    private static TokenUsage Add(TokenUsage left, TokenUsage right) =>
        new(left.PromptTokens + right.PromptTokens, left.CompletionTokens + right.CompletionTokens);
}
