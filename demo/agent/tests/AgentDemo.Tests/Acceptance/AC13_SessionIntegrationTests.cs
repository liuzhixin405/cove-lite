using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Core.Memory;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-13 and AC-43 in the command line: the session history, the session events and the context window (card C-08).</summary>
[Trait("AC", "AC-13")]
[Trait("Card", "C-08")]
public class AC13_SessionIntegrationTests : IDisposable
{
    private readonly LocalModelCli _local = new();

    public void Dispose()
    {
        _local.Dispose();
    }

    [Fact]
    public async Task TheSecondTurn_SendsTheFirstTurnToTheModel()
    {
        var answers = new Queue<string>(["第一句的回答", "第二句的回答"]);
        _local.Server.Responder = body => LocalModelCli.Mentions(body, "值得长期记住") ? """{"facts":[]}""" : answers.Dequeue();

        var (exitCode, output) = await _local.RunAsync("分析第一个问题\n分析第二个问题\nexit\n", "chat");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        var secondTurn = _local.Server.RequestBodies[1];
        Assert.True(LocalModelCli.Mentions(secondTurn, "分析第一个问题"), secondTurn.ToJsonString());
        Assert.True(LocalModelCli.Mentions(secondTurn, "第一句的回答"));
    }

    [Fact]
    public async Task EveryTurn_AppendsTheUserTheToolResultsAndTheAnswer_ToTheSessionFile()
    {
        File.WriteAllText(Path.Combine(_local.Cli.Workspace.Root, "a.txt"), "内容");
        // The server only answers with text, so the tool call is written in the JSON action protocol.
        _local.Server.Responder = body =>
        {
            if (LocalModelCli.Mentions(body, "值得长期记住"))
            {
                return """{"facts":[]}""";
            }

            return LocalModelCli.Mentions(body, "观察：")
                ? """{"action":"done","summary":"读完了"}"""
                : """{"tool":"read_file","arguments":{"path":"a.txt"}}""";
        };

        var (exitCode, output) = await _local.RunAsync("读一下 a.txt\nexit\n", "chat", "--protocol", "json");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        var sessionFile = Assert.Single(Directory.GetFiles(Path.Combine(_local.Cli.DataDirectory, DataDirectoryLayout.SessionsDirectory), "*.json", SearchOption.AllDirectories));
        // JsonFileSessionService writes the property names as they are in C#.
        var authors = JsonNode.Parse(File.ReadAllText(sessionFile))!["Events"]!.AsArray()
            .Select(sessionEvent => (string)sessionEvent!["Author"]!)
            .ToArray();
        Assert.Equal(new[] { SessionRecorder.UserAuthor, SessionRecorder.ToolAuthorPrefix + "read_file", SessionRecorder.AssistantAuthor }, authors);
    }

    [Fact]
    public async Task ALongHistory_IsSummarisedByTheFastModel_BeforeTheCall()
    {
        _local.Options.Runtime.ContextWindowTokens = 200;
        var longAnswer = string.Concat(Enumerable.Repeat("这是一段很长的回答。", 200));
        var answers = new Queue<string>([longAnswer, "短回答一", "短回答二", "短回答三"]);
        _local.Server.Responder = body =>
        {
            if (LocalModelCli.Mentions(body, "值得长期记住"))
            {
                return """{"facts":[]}""";
            }

            return LocalModelCli.Mentions(body, "请把下面的对话压缩成一段摘要") ? "之前讨论了一个很长的问题" : answers.Dequeue();
        };

        // The policy keeps the 4 newest messages, so from the fourth turn on the long first answer is among the summarised ones.
        var (exitCode, output) = await _local.RunAsync("分析问题一\n分析问题二\n分析问题三\n分析问题四\nexit\n", "chat");

        Assert.True(exitCode == CliApp.ExitSuccess, output);
        var bodies = _local.Server.RequestBodies.ToList();
        var summaryRequestIndexes = Enumerable.Range(0, bodies.Count)
            .Where(index => LocalModelCli.Mentions(bodies[index], "请把下面的对话压缩成一段摘要"))
            .ToList();
        Assert.NotEmpty(summaryRequestIndexes);
        Assert.All(summaryRequestIndexes, index => Assert.Equal(LocalModelCli.FastModel, _local.Server.RequestedModels[index]));
        // The request of the fourth turn: neither a summary request nor the memory extraction at the end of the chat.
        var lastTurn = bodies.Last(body => LocalModelCli.Mentions(body, "分析问题四")
            && !LocalModelCli.Mentions(body, "请把下面的对话压缩成一段摘要")
            && !LocalModelCli.Mentions(body, "值得长期记住"));
        Assert.True(LocalModelCli.Mentions(lastTurn, "之前讨论了一个很长的问题"));
        Assert.False(LocalModelCli.Mentions(lastTurn, longAnswer));
    }
}
