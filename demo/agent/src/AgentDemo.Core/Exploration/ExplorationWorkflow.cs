using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Safety;

namespace AgentDemo.Core.Exploration;

/// <summary>
/// The research exploration of chapter 21 (Co-Scientist): generate ideas, review them, merge look-alikes, rank them in an Elo tournament, evolve the best
/// ones in the next round, and finish with a meta review. A scientist can stay in the loop and choose what to keep after each round.
/// </summary>
public sealed class ExplorationWorkflow
{
    /// <summary>The best ideas of the last round that are shown to the generator as seeds.</summary>
    public const int SeedCount = 2;

    private static readonly JsonSerializerOptions FileOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) }
    };

    private readonly IChatModel _generator;
    private readonly IdeaReviewer _reviewer;
    private readonly Func<Idea, Idea, CancellationToken, Task<double>> _compare;
    private readonly IInputGuard _inputGuard;
    private readonly OutputGuard _outputGuard;
    private readonly IUserInteraction? _human;
    private readonly StructuredOutputRunner _runner;

    /// <summary>Creates the workflow.</summary>
    /// <param name="generator">Writes the ideas and the meta review.</param>
    /// <param name="reviewer">Reviews the new ideas.</param>
    /// <param name="compare">Compares two ideas: 1 when the first is better, 0 when the second is, 0.5 for a tie.</param>
    /// <param name="inputGuard">Checks the problem before anything starts.</param>
    /// <param name="outputGuard">Cleans every text that is returned or written.</param>
    /// <param name="human">Asks the scientist what to keep after each round; <c>null</c> keeps everything.</param>
    public ExplorationWorkflow(
        IChatModel generator,
        IdeaReviewer reviewer,
        Func<Idea, Idea, CancellationToken, Task<double>> compare,
        IInputGuard inputGuard,
        OutputGuard outputGuard,
        IUserInteraction? human)
    {
        _generator = generator ?? throw new ArgumentNullException(nameof(generator));
        _reviewer = reviewer ?? throw new ArgumentNullException(nameof(reviewer));
        _compare = compare ?? throw new ArgumentNullException(nameof(compare));
        _inputGuard = inputGuard ?? throw new ArgumentNullException(nameof(inputGuard));
        _outputGuard = outputGuard ?? throw new ArgumentNullException(nameof(outputGuard));
        _human = human;
        _runner = new StructuredOutputRunner(generator);
    }

    /// <summary>
    /// Runs the exploration and writes the result to <paramref name="outputPath"/> (a JSON file with indentation; the directory is created). Steps:
    /// the problem goes through the input guard (blocked: <c>ExplorationResult.Fail("输入被拦截：&lt;reason&gt;")</c>); then <paramref name="rounds"/> rounds of
    /// generate (<see cref="GenerateAsync"/>; from round 2 on the two best active ideas of the earlier rounds are the seeds; a
    /// <see cref="StructuredOutputException"/> gives <c>Fail("生成想法失败：&lt;message&gt;")</c>; no idea at all in round 1 gives <c>Fail("没有生成任何候选")</c>;
    /// a later round without ideas just goes on), review (every new idea), merge look-alikes (all active ideas), tournament (all active ideas), and,
    /// when there is a human, the question which ideas to keep. At the end the meta review (<see cref="MetaReviewAsync"/>) is written for the ranked ideas;
    /// the text of the ideas and the meta review go through the output guard before they are returned and written. When no idea is active at the end:
    /// <c>Fail("没有可排名的想法")</c>.
    /// </summary>
    public async Task<ExplorationResult> RunAsync(string problem, int rounds, int ideasPerRound, string outputPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(problem);
        ArgumentOutOfRangeException.ThrowIfLessThan(rounds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(ideasPerRound, 1);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var verdict = await _inputGuard.CheckAsync(problem, cancellationToken);
        if (!verdict.Allowed)
        {
            return ExplorationResult.Fail($"输入被拦截：{verdict.Reason}");
        }

        var all = new List<Idea>();
        for (var round = 1; round <= rounds; round++)
        {
            var seeds = RankedActive(all).Take(SeedCount).ToList();
            IReadOnlyList<string> texts;
            try
            {
                texts = await GenerateAsync(problem, seeds, ideasPerRound, cancellationToken);
            }
            catch (StructuredOutputException exception)
            {
                return ExplorationResult.Fail($"生成想法失败：{exception.Message}");
            }

            if (texts.Count == 0 && round == 1)
            {
                return ExplorationResult.Fail("没有生成任何候选");
            }

            // The ids count up over the whole run: the next number is the count of all ideas so far plus one.
            var added = texts.Select((text, index) => new Idea { Id = $"IDEA-{all.Count + index + 1:000}", Text = text, Round = round }).ToList();
            all.AddRange(added);

            foreach (var idea in added)
            {
                await _reviewer.ReviewAsync(idea, problem, cancellationToken);
            }

            var active = all.Where(idea => idea.Status == IdeaStatus.Active).ToList();
            IdeaDeduplicator.Deduplicate(active);
            active = all.Where(idea => idea.Status == IdeaStatus.Active).ToList();
            await EloRanker.RunTournamentAsync(active, _compare, cancellationToken);

            if (_human != null)
            {
                await AskWhichToKeepAsync(all, round, cancellationToken);
            }
        }

        var ranked = RankedActive(all).ToList();
        if (ranked.Count == 0)
        {
            return ExplorationResult.Fail("没有可排名的想法");
        }

        var meta = await MetaReviewAsync(problem, ranked, cancellationToken);
        var result = new ExplorationResult(true, null, ranked.Select(Cleaned).ToList(), _outputGuard.Check(meta, null).Text);
        await WriteFileAsync(outputPath, problem, rounds, all, result, cancellationToken);
        return result;
    }

    /// <summary>
    /// Asks the generator for new ideas: <c>_runner.RunAsync</c> with <c>{"ideas":["…","…"]}</c> as the expected JSON (a reply without the field <c>ideas</c> is
    /// invalid). The messages: a system message that says the model is a research scientist who proposes ideas for the problem, and a user message with
    /// the problem, the number of ideas wanted (<paramref name="count"/>), the JSON format, and, when there are <paramref name="seeds"/>, their texts
    /// with the instruction to improve them or combine them into better ideas. The result is the idea texts, trimmed, blank ones removed, duplicates (ordinal)
    /// removed, at most <paramref name="count"/> of them. An empty <c>ideas</c> array gives an empty list.
    /// </summary>
    private async Task<IReadOnlyList<string>> GenerateAsync(string problem, IReadOnlyList<Idea> seeds, int count, CancellationToken cancellationToken)
    {
        var request = new System.Text.StringBuilder();
        request.AppendLine($"问题：{problem}");
        request.AppendLine($"请提出 {count} 个候选想法。");
        if (seeds.Count > 0)
        {
            request.AppendLine("上一轮表现最好的想法如下，请改进它们，或者把它们组合成更好的想法：");
            foreach (var seed in seeds)
            {
                request.AppendLine($"- {seed.Text}");
            }
        }

        request.Append("只输出 JSON，格式：{\"ideas\":[\"想法一\",\"想法二\"]}");
        var messages = new[]
        {
            ChatMessage.System("你是一位研究科学家，针对给定的问题提出新颖而可行的研究想法。"),
            ChatMessage.User(request.ToString())
        };

        var reply = await _runner.RunAsync<IdeasReply>(
            messages,
            parsed => parsed.Ideas == null ? ["缺少字段 ideas"] : [],
            cancellationToken);
        return reply.Ideas!
            .Select(text => text?.Trim() ?? "")
            .Where(text => text.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(count)
            .ToList();
    }

    private sealed record IdeasReply(List<string?>? Ideas);

    /// <summary>
    /// One model call (<c>_generator.CompleteAsync</c>) that asks for a meta review of the ranked ideas: the message names the problem, lists every idea
    /// (number, text, rating rounded to a whole number, and the summaries of its reviews) and asks for the common strengths, the common problems and the
    /// suggested next steps, in that order, in plain text. Returns the trimmed reply (empty when the model said nothing).
    /// </summary>
    private async Task<string> MetaReviewAsync(string problem, IReadOnlyList<Idea> ranked, CancellationToken cancellationToken)
    {
        var listing = new System.Text.StringBuilder();
        for (var index = 0; index < ranked.Count; index++)
        {
            var idea = ranked[index];
            listing.AppendLine($"{index + 1}. {idea.Text}（评分 {idea.Rating:0}）");
            foreach (var review in idea.Reviews)
            {
                listing.AppendLine($"   - {review.Reviewer}：{review.Summary}");
            }
        }

        var request = new ChatRequest
        {
            Messages =
            [
                ChatMessage.System("你是研究项目的元审查者，综合所有想法和评审意见给出总结。"),
                ChatMessage.User($"问题：{problem}\n\n排名后的想法和评审：\n{listing}\n请依次写出：共同的优点、共同的问题、建议的下一步。用普通文字回答。")
            ]
        };
        var response = await _generator.CompleteAsync(request, cancellationToken);
        return response.Content.Trim();
    }

    private static IEnumerable<Idea> RankedActive(IEnumerable<Idea> ideas) =>
        ideas.Where(idea => idea.Status == IdeaStatus.Active)
            .OrderByDescending(idea => idea.Rating)
            .ThenBy(idea => idea.Id, StringComparer.Ordinal);

    /// <summary>
    /// Asks which of the active ideas to keep (comma separated ids); the others become <see cref="IdeaStatus.Dropped"/>. An empty
    /// answer keeps all, and so does an answer in which no id is one of the active ideas (a typo must not drop every idea); ids that
    /// match no active idea are reported to the user as ignored.
    /// </summary>
    private async Task AskWhichToKeepAsync(List<Idea> all, int round, CancellationToken cancellationToken)
    {
        var active = RankedActive(all).ToList();
        if (active.Count == 0)
        {
            return;
        }

        // What the scientist sees is output too: it goes through the output guard like the returned and written texts.
        var listing = string.Join("\n", active.Select(idea => $"{idea.Id}（{idea.Rating:0.##}）{_outputGuard.Check(idea.Text, null).Text}"));
        var answer = await _human!.AskAsync($"第 {round} 轮结束。保留哪些想法？请输入编号，用逗号分隔，直接回车保留全部：\n{listing}", cancellationToken);
        var keep = answer.Split([',', '，', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => id.ToUpperInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (keep.Count == 0)
        {
            return;
        }

        var activeIds = active.Select(idea => idea.Id).ToHashSet(StringComparer.Ordinal);
        var unknownIds = keep.Where(id => !activeIds.Contains(id)).ToList();
        if (unknownIds.Count == keep.Count)
        {
            _human.Notify($"没有找到编号 {string.Join("、", unknownIds)}，保留全部想法");
            return;
        }

        if (unknownIds.Count > 0)
        {
            _human.Notify($"没有找到编号 {string.Join("、", unknownIds)}，已忽略");
        }

        foreach (var idea in active.Where(idea => !keep.Contains(idea.Id)))
        {
            idea.Status = IdeaStatus.Dropped;
        }
    }

    /// <summary>A copy of the idea whose text and review summaries went through the output guard (for everything that is returned, shown or written).</summary>
    private Idea Cleaned(Idea idea) => new()
    {
        Id = idea.Id,
        Text = _outputGuard.Check(idea.Text, null).Text,
        Round = idea.Round,
        Rating = idea.Rating,
        Reviews = idea.Reviews.Select(review => review with { Summary = _outputGuard.Check(review.Summary, null).Text }).ToList(),
        Status = idea.Status,
        MergedInto = idea.MergedInto
    };

    private async Task WriteFileAsync(string path, string problem, int rounds, IReadOnlyList<Idea> all, ExplorationResult result, CancellationToken cancellationToken)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var document = new
        {
            Problem = problem,
            Rounds = rounds,
            Ranked = result.Ranked,
            Others = all.Where(idea => idea.Status != IdeaStatus.Active).Select(Cleaned).ToList(),
            result.MetaReview
        };
        await File.WriteAllTextAsync(path, JsonSerializer.Serialize(document, FileOptions), cancellationToken);
    }
}
