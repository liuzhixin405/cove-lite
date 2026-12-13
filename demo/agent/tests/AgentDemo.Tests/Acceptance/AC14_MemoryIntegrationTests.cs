using AgentDemo.Cli;
using AgentDemo.Core.Memory;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-14 in the command line: the chat stores its facts at the end, and the next run recalls them into the system prompt (card C-08).</summary>
[Trait("AC", "AC-14")]
[Trait("Card", "C-08")]
public class AC14_MemoryIntegrationTests : IDisposable
{
    private const string ExtractorReply = """{"facts":[{"key":"favorite_food","value":"用户喜欢川菜","kind":"Semantic"}]}""";

    private readonly LocalModelCli _local = new();

    public void Dispose()
    {
        _local.Dispose();
    }

    private string MemoryFile => Path.Combine(_local.Cli.DataDirectory, DataDirectoryLayout.MemoryFile);

    [Fact]
    public async Task TheEndOfAChat_StoresTheFacts_WhichTheMemoryCommandAndTheNextRunSee()
    {
        _local.Server.Responder = body => LocalModelCli.Mentions(body, "值得长期记住") ? ExtractorReply : "好的";

        var (chatExitCode, chatOutput) = await _local.RunAsync("我喜欢川菜\nexit\n", "chat");

        Assert.True(chatExitCode == CliApp.ExitSuccess, chatOutput);
        Assert.Contains("已记住 1 条长期记忆", chatOutput);
        Assert.Equal(LocalModelCli.FastModel, _local.Server.RequestedModels[^1]);

        var (_, listOutput) = await _local.RunAsync("", "memory", "list");
        Assert.Contains("favorite_food", listOutput);

        await _local.RunAsync("", "run", "推荐一家川菜馆", "--no-feedback");
        var systemPrompt = LocalModelCli.SystemPromptOf(_local.Server.RequestBodies[^1]);
        Assert.Contains("# 相关记忆", systemPrompt);
        Assert.Contains("用户喜欢川菜", systemPrompt);
    }

    [Fact]
    public async Task AtMostMaxRecalledMemories_AreRecalled()
    {
        _local.Options.Memory.MaxRecalledMemories = 1;
        var store = new JsonMemoryStore(MemoryFile, TimeProvider.System);
        await store.PutAsync(UserMemoryNamespace.For("local"), "food", "用户喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(UserMemoryNamespace.For("local"), "spicy", "用户能吃辣的川菜", MemoryKind.Semantic, CancellationToken.None);

        await _local.RunAsync("", "run", "推荐川菜", "--no-feedback");

        var systemPrompt = LocalModelCli.SystemPromptOf(_local.Server.RequestBodies.Single());
        var recalledLines = systemPrompt.Split('\n').Count(line => line.StartsWith("- ", StringComparison.Ordinal) && line.Contains("川菜", StringComparison.Ordinal));
        Assert.Equal(1, recalledLines);
    }

    [Fact]
    public async Task AnotherUsersMemories_AreNotRecalled()
    {
        var store = new JsonMemoryStore(MemoryFile, TimeProvider.System);
        await store.PutAsync(UserMemoryNamespace.For("bob"), "food", "bob 喜欢川菜", MemoryKind.Semantic, CancellationToken.None);
        await store.PutAsync(UserMemoryNamespace.For("local"), "spicy", "用户能吃辣的川菜", MemoryKind.Semantic, CancellationToken.None);

        await _local.RunAsync("", "run", "推荐川菜", "--no-feedback");

        // The local user's memory is recalled (so recall works at all), bob's is not.
        var systemPrompt = LocalModelCli.SystemPromptOf(_local.Server.RequestBodies.Single());
        Assert.Contains("用户能吃辣的川菜", systemPrompt);
        Assert.DoesNotContain("bob 喜欢川菜", systemPrompt);
    }

    [Fact]
    public async Task AFailingExtraction_OnlyWarns()
    {
        // The turn is a reasoning task (strong model); only the extraction at the end uses the fast model, which fails.
        _local.Server.FailingModels.Add(LocalModelCli.FastModel);

        var (exitCode, output) = await _local.RunAsync("分析一下我为什么喜欢川菜\nexit\n", "chat");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        Assert.Contains(FakeOpenAiServer.AnswerOf(LocalModelCli.StrongModel), output);
        Assert.Contains("[警告] 没能整理长期记忆", output);
    }
}

/// <summary>AC-15 in the command line: every run leaves an experience, and a similar task later sees it in its system prompt (card C-08).</summary>
[Trait("AC", "AC-15")]
[Trait("Card", "C-08")]
public class AC15_ExperienceIntegrationTests : IDisposable
{
    private readonly LocalModelCli _local = new();

    public void Dispose()
    {
        _local.Dispose();
    }

    [Fact]
    public async Task AFailedRun_IsRecordedAsALesson_AndASimilarTaskSeesIt()
    {
        _local.Server.FailingModels.Add(LocalModelCli.StrongModel);
        var (failedExitCode, _) = await _local.RunAsync("", "run", "分析登录接口的空指针异常", "--no-feedback");
        Assert.Equal(CliApp.ExitTaskNotCompleted, failedExitCode);

        _local.Server.FailingModels.Clear();
        await _local.RunAsync("", "run", "分析登录接口的空指针异常原因", "--no-feedback");

        var systemPrompt = LocalModelCli.SystemPromptOf(_local.Server.RequestBodies[^1]);
        Assert.Contains("# 过往经验", systemPrompt);
        Assert.Contains("分析登录接口的空指针异常", systemPrompt);
        Assert.Contains("失败", systemPrompt);
    }

    [Fact]
    public async Task AnUnrelatedTask_GetsNoExperience()
    {
        await _local.RunAsync("", "run", "分析登录接口的空指针异常", "--no-feedback");

        await _local.RunAsync("", "run", "今天几号", "--no-feedback");

        Assert.DoesNotContain("# 过往经验", LocalModelCli.SystemPromptOf(_local.Server.RequestBodies[^1]));
    }
}
