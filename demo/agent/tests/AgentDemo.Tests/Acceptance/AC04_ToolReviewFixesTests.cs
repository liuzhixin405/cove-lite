using System.Text;
using AgentDemo.Core.Agents;
using AgentDemo.Core.Goals;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Observability;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>Defects of the tools found in the final review (2026-12-13); each test is the scenario that showed one.</summary>
[Trait("AC", "AC-04")]
[Trait("Card", "C-26")]
public class AC04_ToolReviewFixesTests : IDisposable
{
    private static readonly byte[] Utf8ByteOrderMark = [0xEF, 0xBB, 0xBF];

    private readonly TempWorkspace _workspace = new();
    private readonly IReadOnlyDictionary<string, IAgentTool> _legacyTools =
        LegacyToolAdapter.CreateDefaults().ToDictionary(tool => tool.Name);

    public void Dispose() => _workspace.Dispose();

    /// <summary>A context like the runtime's: the data directory is protected.</summary>
    private ToolContext ContextWithDataDirectory(string dataDirectoryName = ".agent")
    {
        var dataDirectory = Path.Combine(_workspace.Root, dataDirectoryName);
        return new ToolContext
        {
            WorkspaceRoot = _workspace.Root,
            Paths = new WorkspacePathResolver(_workspace.Root, dataDirectory),
            RunId = "test-run",
            State = new SharedState(),
            User = new FakeUserInteraction(),
            Trace = NullTraceSink.Instance,
            DataDirectory = dataDirectory
        };
    }

    private Task<ToolResult> Run(IAgentTool tool, string argumentsJson, ToolContext? context = null) =>
        tool.InvokeAsync(ToolArguments.Parse(argumentsJson), context ?? ContextWithDataDirectory(), CancellationToken.None);

    private Task<ToolResult> RunLegacy(string toolName, string argumentsJson, ToolContext? context = null) =>
        Run(_legacyTools[toolName], argumentsJson, context);

    private void WriteBytes(string relativePath, byte[] bytes)
    {
        var fullPath = _workspace.PathOf(relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        File.WriteAllBytes(fullPath, bytes);
    }

    private string ReadExactText(string relativePath) => Encoding.UTF8.GetString(File.ReadAllBytes(_workspace.PathOf(relativePath)));

    private static byte[] WithByteOrderMark(string text) => Utf8ByteOrderMark.Concat(Encoding.UTF8.GetBytes(text)).ToArray();

    [Fact]
    public async Task ReadFile_OfAnEmptyFile_IsAnEmptySuccess()
    {
        _workspace.WriteFile("empty.txt", "");

        var result = await RunLegacy("read_file", """{"path":"empty.txt"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("", result.Output);
    }

    [Fact]
    public async Task EditLines_KeepsTheOtherLineEndings_TheByteOrderMark_AndTheMissingFinalNewline()
    {
        WriteBytes("a.txt", WithByteOrderMark("one\r\ntwo\nthree"));

        var result = await RunLegacy("edit_lines", """{"path":"a.txt","content":"TWO\n","start":2,"end":2}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal(WithByteOrderMark("one\r\nTWO\nthree"), File.ReadAllBytes(_workspace.PathOf("a.txt")));
    }

    [Fact]
    public async Task EditLines_NewLinesGetTheMainLineEndingOfTheFile()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("a\r\nb\r\nc\r\n"));

        var result = await RunLegacy("edit_lines", """{"path":"a.txt","content":"x\ny","after":1}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("a\r\nx\r\ny\r\nb\r\nc\r\n", ReadExactText("a.txt"));
    }

    [Fact]
    public async Task EditLines_InsertAfterALastLineWithoutNewline_SeparatesTheLines()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("a\nb"));

        var result = await RunLegacy("edit_lines", """{"path":"a.txt","content":"c","after":2}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("a\nb\nc", ReadExactText("a.txt"));
    }

    [Fact]
    public async Task EditLines_EmptyContent_DeletesTheLines()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("a\nb\nc\n"));

        var result = await RunLegacy("edit_lines", """{"path":"a.txt","content":"","start":2,"end":2}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("a\nc\n", ReadExactText("a.txt"));
    }

    [Fact]
    public async Task ReplaceText_InAFileWithMixedLineEndings_ChangesOnlyTheMatch()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("a\r\nb\nc\r\n"));

        var result = await Run(new ReplaceTextTool(), """{"path":"a.txt","old":"b\nc","new":"B\nC"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("a\r\nB\nC\r\n", ReadExactText("a.txt"));
    }

    [Fact]
    public async Task ReplaceText_AnOldTextStartingWithALineBreak_IsOneMatch_WithTheFilesLineBreak()
    {
        WriteBytes("a.txt", Encoding.UTF8.GetBytes("x\r\ny\nz"));

        var result = await Run(new ReplaceTextTool(), """{"path":"a.txt","old":"\ny","new":"\nY"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("x\r\nY\nz", ReadExactText("a.txt"));
    }

    [Fact]
    public async Task SearchFiles_SkipsTheConfiguredDataDirectory()
    {
        _workspace.WriteFile("a.txt", "secret-word");
        _workspace.WriteFile("agent-data/memory.json", "secret-word");

        var result = await RunLegacy("search_files", """{"pattern":"secret-word"}""", ContextWithDataDirectory("agent-data"));

        Assert.True(result.Success, result.Error);
        Assert.Contains("a.txt", result.Output);
        Assert.DoesNotContain("agent-data", result.Output);
    }

    [Fact]
    public async Task SearchFiles_AnInvalidPattern_FailsWithTheReason()
    {
        var result = await RunLegacy("search_files", """{"pattern":"("}""");

        Assert.False(result.Success);
        Assert.Contains("Invalid pattern", result.Error);
    }

    [Fact]
    public async Task SearchFiles_ARunawayPattern_StopsAtTheTimeout()
    {
        _workspace.WriteFile("a.txt", new string('a', 40) + "!");

        var result = await RunLegacy("search_files", """{"pattern":"(a+)+$"}""");

        Assert.False(result.Success);
        Assert.Contains("took longer", result.Error);
    }

    [Theory]
    [InlineData("write_file", """{"path":".agent/memory.json","content":"[]"}""")]
    [InlineData("read_file", """{"path":".agent/memory.json"}""")]
    [InlineData("edit_lines", """{"path":".agent/audit.jsonl","content":"x","after":0}""")]
    public async Task TheDataDirectory_CannotBeReadOrChangedByTheModelsTools(string toolName, string argumentsJson)
    {
        _workspace.WriteFile(".agent/memory.json", "[]");
        _workspace.WriteFile(".agent/audit.jsonl", "");

        var result = await RunLegacy(toolName, argumentsJson);

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.PermissionDenied, result.ErrorKind);
        Assert.Equal("[]", _workspace.ReadFile(".agent/memory.json"));
    }

    [Fact]
    public async Task ReplaceText_InTheDataDirectory_IsPermissionDenied()
    {
        _workspace.WriteFile(".agent/memory.json", "[]");

        var result = await Run(new ReplaceTextTool(), """{"path":".agent/memory.json","old":"[]","new":"[1]"}""");

        Assert.Equal(ToolErrorKind.PermissionDenied, result.ErrorKind);
        Assert.Equal("[]", _workspace.ReadFile(".agent/memory.json"));
    }

    [Fact]
    public async Task ListDir_HidesAConfiguredDataDirectory()
    {
        _workspace.WriteFile("agent-data/memory.json", "[]");
        _workspace.WriteFile("src/a.txt", "");

        var result = await Run(new ListDirTool(), """{"path":"."}""", ContextWithDataDirectory("agent-data"));

        Assert.True(result.Success, result.Error);
        Assert.Contains("src/", result.Output);
        Assert.DoesNotContain("agent-data", result.Output);
    }

    [Fact]
    public async Task TheRuntime_ProtectsItsDataDirectory()
    {
        using var harness = new RuntimeHarness { AutoApprove = true };
        harness.Workspace.WriteFile(".agent/memory.json", "[]");
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTool("write_file", """{"path":".agent/memory.json","content":"[{\"key\":\"x\"}]"}"""),
            ScriptedChatModel.Text("完成"));

        await harness.RunAsync(model, "改记忆");

        Assert.Equal("[]", harness.Workspace.ReadFile(".agent/memory.json"));
        Assert.Contains("数据目录", model.Requests[1].Messages[^1].Content);
    }

    [Fact]
    public void APrivateKeyWithoutItsEndLine_IsRedactedToTheEnd()
    {
        var text = "日志：\n-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEAsecretpart";

        var result = new SensitiveDataRedactor().Redact(text);

        Assert.DoesNotContain("MIIEowIBAAKCAQEAsecretpart", result.Text);
        Assert.Contains("[REDACTED:private_key]", result.Text);
        Assert.StartsWith("日志：", result.Text);
    }

    [Fact]
    public async Task AnAllowedNameWithAnExtension_StartsTheProgramOfTheNameWithoutIt()
    {
        var policy = new CommandPolicy(new AgentDemo.Core.Configuration.SafetyOptions { AllowedCommands = ["dotnet"] });
        string[] argv = ["dotnet.sh", "--version"];
        Assert.True(policy.Check(argv).Allowed);

        var result = await new ProcessCommandRunner().RunAsync(argv, _workspace.Root, TimeSpan.FromSeconds(60), CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task TwoQuestionsInOneTurn_AreAskedOneAfterTheOther()
    {
        using var harness = new RuntimeHarness { User = new FakeUserInteraction { AnswerDelay = TimeSpan.FromMilliseconds(100) } };
        harness.Tools.Register(new AskUserTool());
        var model = new ScriptedChatModel(
            ScriptedChatModel.CallTools(("ask_user", """{"question":"第一问"}""", "c1"), ("ask_user", """{"question":"第二问"}""", "c2")),
            ScriptedChatModel.Text("问完了"));

        var result = await harness.RunAsync(model, "问两个问题");

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.Equal(new[] { "第一问", "第二问" }, harness.User.Questions);
        Assert.Equal(1, harness.User.MostQuestionsAtOnce);
    }
}
