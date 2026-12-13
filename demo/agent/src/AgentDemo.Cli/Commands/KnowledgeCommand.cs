using AgentDemo.Core.Configuration;
using AgentDemo.Core.Rag;

namespace AgentDemo.Cli.Commands;

/// <summary>The <c>kb</c> command: builds the index of the knowledge base and searches it.</summary>
internal static class KnowledgeCommand
{
    /// <summary>The name of the index file inside the data directory.</summary>
    public const string IndexFileName = "index.json";

    public static string IndexPath(string dataDirectory) => Path.Combine(dataDirectory, IndexFileName);

    public static KnowledgeBase CreateKnowledgeBase(AgentDemoOptions options, string workspace, string dataDirectory, IEmbedder? embedder) =>
        new(workspace, options.Rag, IndexPath(dataDirectory), new Chunker(options.Rag.ChunkSize, options.Rag.ChunkOverlap), embedder, dataDirectory);

    public static async Task<int> RunAsync(CliSession session, CliArguments arguments, CancellationToken cancellationToken)
    {
        var knowledgeBase = CreateKnowledgeBase(session.Options, session.Workspace, session.DataDirectory, session.Embedder);
        knowledgeBase.WarningRaised += warning => session.Output.WriteLine("警告：" + warning);
        if (arguments.SubCommand == "index")
        {
            var report = await knowledgeBase.IndexAsync(cancellationToken);
            await session.Output.WriteLineAsync($"索引完成：新增 {report.Added}，更新 {report.Updated}，删除 {report.Removed}，未变 {report.Unchanged}");
            return CliApp.ExitSuccess;
        }

        var hits = await knowledgeBase.SearchAsync(arguments.Task!, session.Options.Rag.TopK, cancellationToken);
        foreach (var hit in hits)
        {
            await session.Output.WriteLineAsync($"[{hit.Chunk.Id}] {hit.Score:0.###}  {Preview(hit.Chunk.Text)}");
        }

        if (hits.Count == 0)
        {
            await session.Output.WriteLineAsync("没有找到。先运行 kb index 建立索引。");
        }

        return hits.Count == 0 ? CliApp.ExitTaskNotCompleted : CliApp.ExitSuccess;
    }

    private static string Preview(string text)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= 120 ? line : line[..120] + "…";
    }
}
