namespace AgentDemo.Core.Rag;

/// <summary>A file to be put into the knowledge base.</summary>
/// <param name="RelativePath">Path relative to the workspace root, always with <c>/</c> (for example <c>docs/refund.md</c>).</param>
/// <param name="Text">The file's text.</param>
/// <param name="LastModified">When the file was last changed.</param>
public sealed record SourceDocument(string RelativePath, string Text, DateTimeOffset LastModified);

/// <summary>A piece of a document that is stored and found as one unit.</summary>
/// <param name="Id"><c>&lt;RelativePath&gt;#&lt;Index&gt;</c>, for example <c>docs/refund.md#0</c>.</param>
/// <param name="Source">Relative path of the document.</param>
/// <param name="Text">The text of the chunk (without the heading line).</param>
/// <param name="HeadingPath">The headings above the chunk, for example <c>退款 &gt; 时限</c>; empty before the first heading.</param>
/// <param name="LastModified">Modification time of the document.</param>
/// <param name="Index">Number of the chunk in its document, from 0.</param>
public sealed record Chunk(string Id, string Source, string Text, string HeadingPath, DateTimeOffset LastModified, int Index)
{
    /// <summary>The text that is searched: the heading path and the text.</summary>
    public string SearchText => HeadingPath.Length == 0 ? Text : $"{HeadingPath}\n{Text}";
}

/// <summary>A chunk found by a search.</summary>
/// <param name="Chunk">The chunk.</param>
/// <param name="Score">Higher is better; scores of different searches or kinds are not comparable.</param>
public sealed record RetrievalHit(Chunk Chunk, double Score);

/// <summary>The hits of a hybrid search and the problems met on the way.</summary>
/// <param name="Hits">Best first.</param>
/// <param name="Warnings">For example <c>嵌入不可用，只使用关键字检索</c>.</param>
public sealed record HybridSearchResult(IReadOnlyList<RetrievalHit> Hits, IReadOnlyList<string> Warnings);

/// <summary>What an indexing run changed, counted in files.</summary>
public sealed record IndexReport(int Added, int Updated, int Removed, int Unchanged);

/// <summary>Turns text into a vector for similarity search.</summary>
public interface IEmbedder
{
    /// <summary>Returns the embedding of the text. A failing service throws <see cref="Llm.ModelCallException"/>.</summary>
    Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken);
}
