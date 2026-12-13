using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Rag;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Reasoning;

/// <summary>
/// A research workflow (chapter 17, deep research; chapter 6, research plan): ask for search queries, search them, reflect on
/// what is still missing, repeat, then write a report in which every claim cites its source.
/// </summary>
public sealed class DeepResearchWorkflow
{
    private static readonly Regex CitationPattern = new(@"\[([^\[\]\r\n]+)\]");

    private readonly IChatModel _model;
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<RetrievalHit>>>> _retrieveInParallel;
    private readonly PromptLibrary _prompts;
    private readonly RunTracer _researcherTracer;
    private readonly RunTracer _writerTracer;
    private readonly int _maxRounds;
    private readonly int _maxQueriesPerRound;

    /// <summary>Prompt template of the query step. Variables: <c>question</c>, <c>gaps</c> (lines <c>- …</c>, empty in round 1), <c>max_queries</c>.</summary>
    public const string QueryTemplateName = "research_queries";

    /// <summary>Prompt template of the reflection step. Variables: <c>question</c>, <c>evidence</c>.</summary>
    public const string ReflectionTemplateName = "research_reflect";

    /// <summary>Prompt template of the report step. Variables: <c>question</c>, <c>evidence</c>.</summary>
    public const string ReportTemplateName = "research_report";

    /// <summary>The most rounds when the caller gives no number.</summary>
    public const int DefaultMaxRounds = 3;

    /// <summary>
    /// The agent name of the trace events of the rounds (queries, search, reflection). The workflow is a sequential team of two roles: the
    /// researcher collects the evidence, the writer turns it into the report.
    /// </summary>
    public const string ResearcherAgentName = "researcher";

    /// <summary>The agent name of the trace event of the report step.</summary>
    public const string WriterAgentName = "writer";

    /// <summary>The tool name in the <c>tool_call</c> events: the search is the one the <c>search_knowledge</c> tool does.</summary>
    public const string SearchToolName = "search_knowledge";

    /// <summary>The line added to a report whose reply stopped at the output limit of the model.</summary>
    public const string TruncatedReportNotice = "（报告到这里被截断了：回复达到了模型的输出上限，可以调大该模型档案的 MaxTokens 后重试。）";

    /// <summary>What replaces a citation of a chunk that was not found.</summary>
    public const string UnverifiedCitation = "[未核实]";

    /// <summary>Creates the workflow.</summary>
    /// <param name="model">The model for all steps.</param>
    /// <param name="retrieveInParallel">Searches several queries at once; the result has one hit list per query, in order.</param>
    /// <param name="prompts">Supplies the three templates.</param>
    /// <param name="trace">Receives the trace events (<c>plan</c>, <c>tool_call</c>, <c>reflection</c>).</param>
    /// <param name="runId">Run id for the trace events.</param>
    /// <param name="maxRounds">Largest number of rounds (at least 1).</param>
    /// <param name="maxQueriesPerRound">Largest number of queries per round (at least 1).</param>
    public DeepResearchWorkflow(
        IChatModel model,
        Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<IReadOnlyList<RetrievalHit>>>> retrieveInParallel,
        PromptLibrary prompts,
        ITraceSink trace,
        string runId,
        int maxRounds = DefaultMaxRounds,
        int maxQueriesPerRound = 3)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(retrieveInParallel);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(trace);
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("Run id must not be blank.", nameof(runId));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(maxRounds, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxQueriesPerRound, 1);

        _model = model;
        _retrieveInParallel = retrieveInParallel;
        _prompts = prompts;
        _researcherTracer = new RunTracer(trace, TimeProvider.System, runId, ResearcherAgentName);
        _writerTracer = new RunTracer(trace, TimeProvider.System, runId, WriterAgentName);
        _maxRounds = maxRounds;
        _maxQueriesPerRound = maxQueriesPerRound;
    }

    /// <summary>
    /// Per round: (1) the query prompt is rendered and sent (<c>JsonMode</c>, temperature 0); the reply is
    /// <c>{"queries":["…"]}</c>; queries are trimmed, blank and repeated ones dropped, at most <c>maxQueriesPerRound</c> kept; a
    /// reply that cannot be read, or without a query, uses the question as the only query. A <c>plan</c> trace event
    /// (<c>Data["round"]</c>, <c>Data["queries"]</c>) is written. (2) <c>retrieveInParallel</c> searches the queries; a
    /// <c>tool_call</c> event (<c>Data["tool"]</c> = <see cref="SearchToolName"/>, <c>Data["round"]</c>, <c>Data["queries"]</c>,
    /// <c>Data["hits"]</c> = number of different chunks) is written. Chunks found
    /// in any round are collected by id (the first copy stays). (3) The reflection prompt (<c>evidence</c> = all chunks collected
    /// so far, one block <c>[&lt;id&gt;] &lt;text&gt;</c> per chunk separated by a blank line) is sent (<c>JsonMode</c>, temperature 0);
    /// the reply is <c>{"gaps":["…"],"sufficient":true|false}</c>; the research stops after this round when
    /// <c>sufficient</c> is true or <c>gaps</c> is empty; an unreadable reply counts as sufficient. A <c>reflection</c> event
    /// (<c>Data["round"]</c>, <c>Data["gaps"]</c>) is written. The next round's query prompt gets the gaps. After the last round the
    /// report prompt (with all evidence) is sent (temperature 0.2, no JSON mode) and its reply, thinking removed
    /// (<c>ReasoningText.StripThinking</c>), is the report. Every <c>[x]</c> in the report where x is not the id of a collected
    /// chunk is replaced by <see cref="UnverifiedCitation"/>; <c>Citations</c> lists the distinct ids that remain; a <c>model_call</c> event
    /// (<c>Data["step"]</c> = <c>report</c>, <c>Data["citations"]</c>, <c>Data["truncated"]</c>) is written; a report that stopped at the
    /// output limit ends with <see cref="TruncatedReportNotice"/>. The events of the rounds have the agent name
    /// <see cref="ResearcherAgentName"/>, the one of the report <see cref="WriterAgentName"/>. When the rounds ran out
    /// with gaps still open, the report gets <c>\n\n未解决的缺口：\n- …</c> (one line per gap) at its end and the gaps are
    /// <c>UnresolvedGaps</c>. Model failures are not caught.
    /// </summary>
    public async Task<ResearchReport> RunAsync(string question, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new ArgumentException("Question must not be blank.", nameof(question));
        }

        var evidence = new Dictionary<string, Chunk>();
        var evidenceOrder = new List<string>();
        var rounds = new List<ResearchRound>();
        var gaps = new List<string>();

        for (var round = 1; round <= _maxRounds; round++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var queries = await GenerateQueriesAsync(question, gaps, round, cancellationToken);
            var hitIds = await RetrieveAndCollectAsync(queries, round, evidence, evidenceOrder, cancellationToken);
            var (roundGaps, sufficient) = await ReflectAsync(question, evidence, evidenceOrder, round, cancellationToken);

            var recordedGaps = sufficient || roundGaps.Count == 0 ? new List<string>() : roundGaps;
            rounds.Add(new ResearchRound(queries, hitIds, recordedGaps));
            gaps = recordedGaps;

            if (sufficient || gaps.Count == 0)
            {
                break;
            }
        }

        return await WriteReportAsync(question, evidence, evidenceOrder, gaps, rounds, cancellationToken);
    }

    private async Task<IReadOnlyList<string>> GenerateQueriesAsync(string question, List<string> gaps, int round, CancellationToken cancellationToken)
    {
        var gapsText = gaps.Count == 0 ? "" : string.Join("\n", gaps.Select(gap => "- " + gap));
        var variables = new Dictionary<string, string>
        {
            ["question"] = question,
            ["gaps"] = gapsText,
            ["max_queries"] = _maxQueriesPerRound.ToString(CultureInfo.InvariantCulture)
        };
        var promptText = _prompts.Get(QueryTemplateName).Render(variables);
        var request = new ChatRequest { Messages = [ChatMessage.User(promptText)], JsonMode = true, Temperature = 0 };
        var response = await _model.CompleteAsync(request, cancellationToken);
        var queries = ParseQueries(response.Content, question.Trim());
        var planData = new JsonObject { ["round"] = round };
        var queryArray = new JsonArray();
        foreach (var query in queries)
        {
            queryArray.Add(query);
        }

        planData["queries"] = queryArray;
        _researcherTracer.Write(TraceKinds.Plan, planData);
        return queries;
    }

    private List<string> ParseQueries(string? content, string fallback)
    {
        var result = new List<string>();
        if (!JsonExtraction.TryExtract(content, out var node, out _))
        {
            return [fallback];
        }

        JsonArray? array = node as JsonArray;
        if (array is null && node is JsonObject reply && reply["queries"] is JsonArray queriesArray)
        {
            array = queriesArray;
        }

        if (array is null)
        {
            return [fallback];
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            if (result.Count >= _maxQueriesPerRound)
            {
                break;
            }

            if (item is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
            {
                continue;
            }

            var text = value.GetValue<string>().Trim();
            if (text.Length == 0 || !seen.Add(text))
            {
                continue;
            }

            result.Add(text);
        }

        return result.Count == 0 ? [fallback] : result;
    }

    private async Task<IReadOnlyList<string>> RetrieveAndCollectAsync(
        IReadOnlyList<string> queries, int round,
        Dictionary<string, Chunk> evidence, List<string> evidenceOrder,
        CancellationToken cancellationToken)
    {
        var results = await _retrieveInParallel(queries, cancellationToken);
        var hitIds = new List<string>();
        var seen = new HashSet<string>();
        foreach (var hits in results)
        {
            foreach (var hit in hits)
            {
                if (seen.Add(hit.Chunk.Id))
                {
                    hitIds.Add(hit.Chunk.Id);
                    if (!evidence.ContainsKey(hit.Chunk.Id))
                    {
                        evidence[hit.Chunk.Id] = hit.Chunk;
                        evidenceOrder.Add(hit.Chunk.Id);
                    }
                }
            }
        }

        var toolData = new JsonObject
        {
            ["tool"] = SearchToolName,
            ["round"] = round,
            ["queries"] = new JsonArray(queries.Select(query => (JsonNode)query).ToArray()),
            ["hits"] = hitIds.Count
        };
        _researcherTracer.Write(TraceKinds.ToolCall, toolData);
        return hitIds;
    }

    private async Task<(List<string> Gaps, bool Sufficient)> ReflectAsync(
        string question, Dictionary<string, Chunk> evidence, List<string> evidenceOrder,
        int round, CancellationToken cancellationToken)
    {
        var evidenceText = FormatEvidence(evidence, evidenceOrder);
        var variables = new Dictionary<string, string> { ["question"] = question, ["evidence"] = evidenceText };
        var promptText = _prompts.Get(ReflectionTemplateName).Render(variables);
        var request = new ChatRequest { Messages = [ChatMessage.User(promptText)], JsonMode = true, Temperature = 0 };
        var response = await _model.CompleteAsync(request, cancellationToken);
        var gaps = new List<string>();
        var sufficient = true;
        if (JsonExtraction.TryExtract(response.Content, out var node, out _) && node is JsonObject reply)
        {
            // Only a real boolean counts; a missing value or another type (such as the text "true") is "not sufficient", and the
            // gaps then decide (no gaps also ends the research).
            sufficient = reply["sufficient"] is JsonValue sufficientValue
                && sufficientValue.TryGetValue<bool>(out var isSufficient)
                && isSufficient;
            if (reply["gaps"] is JsonArray gapsArray)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in gapsArray)
                {
                    if (item is JsonValue value && value.GetValueKind() == JsonValueKind.String)
                    {
                        var text = value.GetValue<string>().Trim();
                        if (text.Length > 0 && seen.Add(text))
                        {
                            gaps.Add(text);
                        }
                    }
                }
            }
        }

        var reflectionData = new JsonObject { ["round"] = round };
        var gapsJson = new JsonArray();
        foreach (var gap in gaps)
        {
            gapsJson.Add(gap);
        }

        reflectionData["gaps"] = gapsJson;
        _researcherTracer.Write(TraceKinds.Reflection, reflectionData);
        return (gaps, sufficient);
    }

    private async Task<ResearchReport> WriteReportAsync(
        string question, Dictionary<string, Chunk> evidence, List<string> evidenceOrder,
        List<string> gaps, List<ResearchRound> rounds, CancellationToken cancellationToken)
    {
        var evidenceText = FormatEvidence(evidence, evidenceOrder);
        var variables = new Dictionary<string, string> { ["question"] = question, ["evidence"] = evidenceText };
        var promptText = _prompts.Get(ReportTemplateName).Render(variables);
        var request = new ChatRequest { Messages = [ChatMessage.User(promptText)], JsonMode = false, Temperature = 0.2 };
        var response = await _model.CompleteAsync(request, cancellationToken);
        var report = ReasoningText.StripThinking(response.Content);
        var citations = new List<string>();
        var citationSeen = new HashSet<string>();
        report = CitationPattern.Replace(report, match =>
        {
            var chunkId = match.Groups[1].Value;
            if (evidence.ContainsKey(chunkId))
            {
                if (citationSeen.Add(chunkId))
                {
                    citations.Add(chunkId);
                }

                return match.Value;
            }

            return UnverifiedCitation;
        });

        // A thinking model spends part of the output limit on thinking; a report cut off there must say so rather than end mid-sentence.
        var wasCutOff = response.FinishReason == "length";
        if (wasCutOff)
        {
            report = report.TrimEnd() + "\n\n" + TruncatedReportNotice;
        }

        _writerTracer.Write(TraceKinds.ModelCall, new JsonObject
        {
            ["step"] = "report",
            ["citations"] = citations.Count,
            ["truncated"] = wasCutOff
        });

        var unresolved = gaps.Count > 0 ? gaps : new List<string>();
        if (unresolved.Count > 0)
        {
            report += "\n\n未解决的缺口：\n" + string.Join("\n", unresolved.Select(gap => "- " + gap));
        }

        return new ResearchReport(report, citations, unresolved, rounds);
    }

    private static string FormatEvidence(Dictionary<string, Chunk> evidence, List<string> evidenceOrder)
    {
        return string.Join("\n\n", evidenceOrder.Select(id => $"[{id}] {evidence[id].Text}"));
    }
}
