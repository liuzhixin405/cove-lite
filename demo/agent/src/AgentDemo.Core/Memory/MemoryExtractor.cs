using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Prompts;
using System.Text.Json.Nodes;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Memory;

/// <summary>
/// Pulls lasting facts out of a conversation and stores them as memories (chapter 8, Memory Bank): the model reads the
/// recent events and answers <c>{"facts":[{"key","value","kind"}]}</c>.
/// </summary>
public sealed class MemoryExtractor
{
    /// <summary>Name of the prompt template; variable <c>conversation</c>.</summary>
    public const string TemplateName = "memory_extractor";

    /// <summary>How many of the latest events the model gets.</summary>
    public const int MaxEvents = 20;

    /// <summary>Agent name in the trace events.</summary>
    public const string TraceAgentName = "memory_extractor";
    private readonly IChatModel _model;
    private readonly IMemoryStore _store;
    private readonly PromptLibrary _prompts;
    private readonly RunTracer _tracer;
    private readonly string _runId;

    /// <summary>Creates the extractor.</summary>
    /// <param name="model">Model that reads the conversation.</param>
    /// <param name="store">Where the facts go.</param>
    /// <param name="prompts">Supplies the <c>memory_extractor</c> template.</param>
    /// <param name="trace">Receives the <see cref="TraceKinds.Memory"/> events.</param>
    /// <param name="runId">Run id written into the trace events.</param>
    public MemoryExtractor(IChatModel model, IMemoryStore store, PromptLibrary prompts, ITraceSink trace, string runId)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _tracer = new RunTracer(trace ?? throw new ArgumentNullException(nameof(trace)), TimeProvider.System, runId, TraceAgentName);
        if (string.IsNullOrWhiteSpace(runId))
        {
            throw new ArgumentException("Run id must not be empty.", nameof(runId));
        }

        _runId = runId;
    }

    /// <summary>
    /// Extracts facts from the last <see cref="MaxEvents"/> events and stores them under the namespace
    /// <c>[userId, "memories"]</c>. Returns how many facts were stored; a fact whose value is already stored under its key
    /// does not count. A reply that cannot be read writes a <see cref="TraceKinds.Memory"/> event with
    /// <c>Data["event"] = "extract_failed"</c> and returns 0.
    /// </summary>
    public async Task<int> ExtractAndStoreAsync(IReadOnlyList<SessionEvent> events, string userId, CancellationToken cancellationToken)
    {
        if (events == null)
        {
            throw new ArgumentNullException(nameof(events));
        }

        if (string.IsNullOrWhiteSpace(userId))
        {
            throw new ArgumentException("User id must not be empty.", nameof(userId));
        }

        if (events.Count == 0)
        {
            return 0;
        }

        var conversation = RenderConversation(events);
        var prompt = _prompts.Get(TemplateName).Render(new Dictionary<string, string> { ["conversation"] = conversation });
        var request = new ChatRequest { Messages = [ChatMessage.User(prompt)], JsonMode = true, Temperature = 0 };
        var response = await _model.CompleteAsync(request, cancellationToken);

        if (!JsonExtraction.TryExtract(response.Content, out var node, out var error) || node is not JsonObject root)
        {
            _tracer.Write(TraceKinds.Memory, new JsonObject { ["event"] = "extract_failed", ["error"] = error });
            return 0;
        }

        if (root["facts"] is not JsonArray facts)
        {
            _tracer.Write(TraceKinds.Memory, new JsonObject { ["event"] = "extract_failed", ["error"] = "missing facts array" });
            return 0;
        }

        var validFacts = ParseFacts(facts);
        return await StoreFactsAsync(validFacts, userId, cancellationToken);
    }

    private static string RenderConversation(IReadOnlyList<SessionEvent> events)
    {
        var recentEvents = events.Count > MaxEvents ? events.Skip(events.Count - MaxEvents).ToList() : events;
        var lines = new List<string>(recentEvents.Count);
        foreach (var sessionEvent in recentEvents)
        {
            lines.Add($"{sessionEvent.Author}: {sessionEvent.Content}");
        }

        return string.Join("\n", lines);
    }

    private static List<(string Key, string Value, MemoryKind Kind)> ParseFacts(JsonArray facts)
    {
        var validFacts = new List<(string, string, MemoryKind)>();
        foreach (var factNode in facts)
        {
            if (factNode is not JsonObject fact)
            {
                continue;
            }

            // TryGetValue: a number or a boolean where text belongs makes the fact unusable, not the extraction fail.
            if (fact["key"] is not JsonValue keyToken || !keyToken.TryGetValue<string>(out var keyText) || string.IsNullOrWhiteSpace(keyText))
            {
                continue;
            }

            if (fact["value"] is not JsonValue valueToken || !valueToken.TryGetValue<string>(out var valueText) || string.IsNullOrWhiteSpace(valueText))
            {
                continue;
            }

            var kind = MemoryKind.Semantic;
            if (fact["kind"] is JsonValue kindToken)
            {
                if (!kindToken.TryGetValue<string>(out var kindText))
                {
                    continue;
                }

                if (!Enum.TryParse<MemoryKind>(kindText, ignoreCase: true, out var parsedKind))
                {
                    continue;
                }

                kind = parsedKind;
            }

            if (kind == MemoryKind.Procedural)
            {
                continue;
            }

            validFacts.Add((keyText.Trim(), valueText.Trim(), kind));
        }

        return validFacts;
    }

    private async Task<int> StoreFactsAsync(List<(string Key, string Value, MemoryKind Kind)> facts, string userId, CancellationToken cancellationToken)
    {
        var memoryNamespace = UserMemoryNamespace.For(userId);
        var storedCount = 0;
        foreach (var (key, value, kind) in facts)
        {
            var existing = await _store.GetAsync(memoryNamespace, key, cancellationToken);
            if (existing is not null && existing.Value == value && existing.Kind == kind)
            {
                continue;
            }

            await _store.PutAsync(memoryNamespace, key, value, kind, cancellationToken);
            storedCount++;
        }

        return storedCount;
    }
}
