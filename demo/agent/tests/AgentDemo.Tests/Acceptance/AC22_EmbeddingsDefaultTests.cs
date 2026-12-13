using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// AC-22: embeddings are off unless they are switched on, both in the code defaults and in the shipped configuration, so the knowledge base
/// works with a model server that has no <c>/embeddings</c> (card C-12; <c>kb index</c> and <c>kb search</c> without one are run in
/// <see cref="AC28_ResearchCliTests"/>).
/// </summary>
[Trait("AC", "AC-22")]
[Trait("Card", "C-12")]
public class AC22_EmbeddingsDefaultTests
{
    [Fact]
    public void TheCodeDefault_IsOff()
    {
        Assert.False(new AgentDemoOptions().Rag.UseEmbeddings);
    }

    [Fact]
    public void TheShippedConfiguration_LeavesItOff()
    {
        var agentDirectory = Path.GetDirectoryName(RepoPaths.EvalsDirectory)!;
        var appSettingsPath = Path.Combine(agentDirectory, "src", "AgentDemo.Cli", "appsettings.json");
        var documentOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

        var settings = JsonNode.Parse(File.ReadAllText(appSettingsPath), documentOptions: documentOptions)!;

        var useEmbeddings = settings["Rag"]?["UseEmbeddings"];
        Assert.True(useEmbeddings is null || useEmbeddings.GetValue<bool>() == false, $"appsettings.json 里 Rag.UseEmbeddings = {useEmbeddings}");
    }
}
