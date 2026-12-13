using System.Text.Json.Nodes;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Hitl;
using AgentDemo.Core.Memory;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>
/// Saves a long-term memory of the current user (chapter 8): <c>save_memory {"key","value","kind"}</c>.
/// The namespace is <c>[userId, "memories"]</c> where the user id is the state value <c>user:id</c> (default <c>local</c>).
/// </summary>
public sealed class SaveMemoryTool : IAgentTool
{
    private readonly IMemoryStore _store;

    /// <summary>Creates the tool.</summary>
    public SaveMemoryTool(IMemoryStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc />
    public string Name => "save_memory";

    /// <inheritdoc />
    public string Description =>
        "Saves something worth remembering across sessions (a fact, an event or a rule) under a short key.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "key":{"type":"string","description":"short name of the memory, for example food_preference"},
          "value":{"type":"string","description":"what to remember"},
          "kind":{"type":"string","enum":["semantic","episodic","procedural"],"description":"semantic (default): a fact; episodic: an event; procedural: a rule for how to act (needs the user's approval)"}},
         "required":["key","value"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.Write;

    /// <inheritdoc />
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        string key = arguments.GetRequiredString("key");
        string value = arguments.GetRequiredString("value");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(value))
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "key 和 value 不能为空");
        }

        string kindString = arguments.GetOptionalString("kind") ?? "semantic";
        if (!Enum.TryParse<MemoryKind>(kindString, ignoreCase: true, out MemoryKind kind))
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "kind 必须是 semantic、episodic 或 procedural");
        }

        if (kind == MemoryKind.Procedural)
        {
            ApprovalAnswer answer = await context.User.RequestApprovalAsync(
                new ApprovalRequest("save_memory", ToolRisk.Write, $"保存程序记忆（会改变智能体的行为）：{key} = {value}", arguments.ToCanonicalJson()),
                cancellationToken);
            if (answer == ApprovalAnswer.Deny)
            {
                return ToolResult.Fail(ToolErrorKind.DeniedByUser, "用户拒绝保存这条程序记忆");
            }
        }

        await _store.PutAsync(MemoryNamespace.For(context), key, value, kind, cancellationToken);
        return ToolResult.Ok($"已保存记忆 {key}");
    }
}

/// <summary>
/// Looks up long-term memories of the current user: <c>recall_memory {"query","top_k"}</c>.
/// </summary>
public sealed class RecallMemoryTool : IAgentTool
{
    /// <summary>The number of memories returned when the call gives no <c>top_k</c>.</summary>
    public const int DefaultTopK = 5;

    private readonly IMemoryStore _store;

    /// <summary>Creates the tool.</summary>
    public RecallMemoryTool(IMemoryStore store)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
    }

    /// <inheritdoc />
    public string Name => "recall_memory";

    /// <inheritdoc />
    public string Description => "Searches the memories saved earlier (also in other sessions) for the given words.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "query":{"type":"string","description":"words to look for"},
          "top_k":{"type":"integer","description":"maximum number of memories to return (default 5)"}},
         "required":["query"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <inheritdoc />
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        string query = arguments.GetRequiredString("query");
        int topK = arguments.GetOptionalInt("top_k") ?? DefaultTopK;
        if (topK < 1)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "top_k 必须大于等于 1");
        }

        IReadOnlyList<MemorySearchHit> hits = await _store.SearchAsync(MemoryNamespace.For(context), query, topK, null, cancellationToken);
        if (hits.Count == 0)
        {
            return ToolResult.Ok("没有相关记忆");
        }

        var lines = new List<string>();
        foreach (MemorySearchHit hit in hits)
        {
            string sanitizedValue = hit.Record.Value.Replace("\r\n", " ").Replace("\n", " ").Replace("\r", " ");
            lines.Add($"- [{hit.Record.Kind}] {hit.Record.Key}: {sanitizedValue}");
        }

        return ToolResult.Ok(string.Join("\n", lines));
    }
}

/// <summary>Provides the memory namespace for the current user.</summary>
internal static class MemoryNamespace
{
    /// <summary>The namespace of <see cref="UserMemoryNamespace"/> for the user in the state value <c>user:id</c>.</summary>
    internal static IReadOnlyList<string> For(ToolContext context)
    {
        return UserMemoryNamespace.For(context.State.Get("user:id"));
    }
}
