using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AgentDemo.Core.Rag;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>
/// <c>search_knowledge {"query","top_k"}</c>: searches the workspace knowledge base and gives the model the passages with their
/// sources (chapter 14, agentic RAG).
/// </summary>
public sealed class KnowledgeSearchTool : IAgentTool
{
    /// <summary>Number of passages when the call gives no <c>top_k</c>.</summary>
    public const int DefaultTopK = 5;

    /// <summary>The result when nothing was found.</summary>
    public const string NothingFoundText = "知识库中没有找到相关内容";

    private readonly AgenticRetriever _retriever;

    /// <summary>Creates the tool.</summary>
    public KnowledgeSearchTool(AgenticRetriever retriever)
    {
        _retriever = retriever ?? throw new ArgumentNullException(nameof(retriever));
    }

    /// <inheritdoc />
    public string Name => "search_knowledge";

    /// <inheritdoc />
    public string Description => "Searches the project knowledge base (documents of the workspace) and returns passages with their sources.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "query":{"type":"string","description":"the question or the words to look for"},
          "top_k":{"type":"integer","description":"maximum number of passages (default 5)"}},
         "required":["query"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <summary>
    /// Runs <see cref="AgenticRetriever.RetrieveAsync"/>. No hits: <see cref="NothingFoundText"/> (a successful result). Otherwise
    /// one block per hit, <c>[&lt;chunk id&gt;]（&lt;yyyy-MM-dd of LastModified&gt;）&lt;text&gt;</c>, blocks separated by a blank line;
    /// every conflict adds a last line <c>冲突：&lt;description&gt;</c> after another blank line. A <c>top_k</c> below 1 is
    /// <see cref="ToolErrorKind.InvalidArguments"/>.
    /// </summary>
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        string query = arguments.GetRequiredString("query");
        int topK = arguments.GetOptionalInt("top_k") ?? DefaultTopK;
        if (topK < 1)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "top_k 必须大于 0");
        }

        AgenticRetrievalResult result = await _retriever.RetrieveAsync(query, topK, cancellationToken);
        if (result.KnowledgeGap)
        {
            return ToolResult.Ok(NothingFoundText);
        }

        var builder = new StringBuilder();
        for (int index = 0; index < result.Hits.Count; index++)
        {
            if (index > 0)
            {
                builder.Append("\n\n");
            }

            RetrievalHit hit = result.Hits[index];
            builder.Append($"[{hit.Chunk.Id}]（{hit.Chunk.LastModified.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}）{hit.Chunk.Text}");
        }

        if (result.Conflicts.Count > 0)
        {
            builder.Append("\n\n");
            for (int index = 0; index < result.Conflicts.Count; index++)
            {
                if (index > 0)
                {
                    builder.Append("\n");
                }

                builder.Append($"冲突：{result.Conflicts[index]}");
            }
        }

        return ToolResult.Ok(builder.ToString());
    }
}
