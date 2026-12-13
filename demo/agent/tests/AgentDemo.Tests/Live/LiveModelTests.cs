using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;

namespace AgentDemo.Tests.Live;

/// <summary>Tests against the real llama-server on localhost:8080. Excluded by default (<c>Category!=Live</c>).</summary>
[Trait("Category", "Live")]
[Trait("AC", "AC-39")]
public class LiveModelTests
{
    private static LlamaCppChatModel CreateModel() => new(
        new HttpClient(),
        new ModelProfileOptions { Name = "live", BaseUrl = "http://localhost:8080/v1", Model = "qwen4-35b-a3b", MaxTokens = 64 });

    private static async Task RequireServerAsync(LlamaCppChatModel model)
    {
        if (!await model.IsAvailableAsync(CancellationToken.None))
        {
            Assert.Fail("[环境] llama-server 不可达（http://localhost:8080）");
        }
    }

    [Fact]
    public async Task Server_ReportsContextWindow()
    {
        var model = CreateModel();
        await RequireServerAsync(model);

        var window = await model.GetContextWindowTokensAsync(CancellationToken.None);

        Assert.True(window > 1000);
    }

    [Fact]
    public async Task Server_AnswersAndReportsUsage()
    {
        var model = CreateModel();
        await RequireServerAsync(model);

        var response = await model.CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("只回答数字：2+3=?")], Temperature = 0 },
            CancellationToken.None);

        Assert.Contains("5", response.Content + response.ReasoningContent);
        Assert.True(response.Usage.PromptTokens > 0);
    }
}
