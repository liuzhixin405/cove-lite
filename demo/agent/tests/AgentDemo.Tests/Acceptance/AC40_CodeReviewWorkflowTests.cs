using System.Text.Json.Nodes;
using AgentDemo.Core.Coding;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Prompts;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-40")]
[Trait("Card", "L-76")]
public class AC40_CodeReviewWorkflowTests
{
    private const string Diff = "diff --git a/a.cs b/a.cs\n+ var x = list[0];\n+ File.Delete(path);";

    private static readonly IReadOnlyDictionary<string, string> Defaults = new Dictionary<string, string>
    {
        ["roles/reviewer"] = "你是代码审查者。\n\ndiff：\n{{diff}}"
    };

    private static CodeReviewWorkflow Create(ScriptedChatModel model) => new(model, new PromptLibrary(null, Defaults));

    private static string Findings(params string[] items) => "[" + string.Join(",", items) + "]";

    private static string Finding(string severity, string file, int? line, string issue, string suggestion = "改一下") =>
        "{\"severity\":\"" + severity + "\",\"file\":\"" + file + "\",\"line\":" + (line?.ToString() ?? "null") + ",\"issue\":\"" + issue + "\",\"suggestion\":\"" + suggestion + "\"}";

    [Fact]
    public async Task TwoProblemsAndOneFalseAlarm_TheReflectionRemovesTheFalseAlarm_AndTheSummaryIsOrdered()
    {
        var first = Findings(
            Finding("P2", "b.cs", 9, "命名不清"),
            Finding("P0", "a.cs", 3, "路径未检查", "校验路径"),
            Finding("P1", "a.cs", 12, "误报：这里其实没问题"));
        var second = Findings(
            Finding("P2", "b.cs", 9, "命名不清"),
            Finding("P0", "a.cs", 3, "路径未检查", "校验路径"));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(first), ScriptedChatModel.Text(second));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal(new[] { "路径未检查", "命名不清" }, result.Findings.Select(finding => finding.Issue).ToArray());
        Assert.Equal(new[] { ReviewSeverity.P0, ReviewSeverity.P2 }, result.Findings.Select(finding => finding.Severity).ToArray());
        Assert.Equal("## P0\n- a.cs:3 路径未检查（建议：校验路径）\n\n## P2\n- b.cs:9 命名不清（建议：改一下）", result.Summary);
        Assert.DoesNotContain("误报", result.Summary);
    }

    [Fact]
    public async Task TheFirstRequest_HasTheTemplateWithTheDiffAsSystemPrompt()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text("[]"));

        await Create(model).ReviewAsync(Diff, CancellationToken.None);

        var request = model.Requests[0];
        Assert.Equal(ChatRole.System, request.Messages[0].Role);
        Assert.Equal("你是代码审查者。\n\ndiff：\n" + Diff, request.Messages[0].Content);
        Assert.Equal(ChatRole.User, request.Messages[1].Role);
        Assert.True(request.JsonMode);
    }

    [Fact]
    public async Task TheReflectionRequest_ReturnsTheFirstFindingsToTheModel()
    {
        var first = Findings(Finding("P1", "a.cs", 3, "空引用"));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(first), ScriptedChatModel.Text("[]"));

        await Create(model).ReviewAsync(Diff, CancellationToken.None);

        var messages = model.Requests[1].Messages;
        Assert.Equal(4, messages.Count);
        Assert.Equal(model.Requests[0].Messages[0], messages[0]);
        Assert.Equal(model.Requests[0].Messages[1], messages[1]);
        Assert.Equal(ChatRole.Assistant, messages[2].Role);
        var echoed = JsonNode.Parse(messages[2].Content)!.AsArray();
        Assert.Equal("a.cs", echoed[0]!["file"]!.GetValue<string>());
        Assert.Equal("P1", echoed[0]!["severity"]!.GetValue<string>());
        Assert.Equal("空引用", echoed[0]!["issue"]!.GetValue<string>());
        Assert.Equal(ChatRole.User, messages[3].Role);
        Assert.Contains("误报", messages[3].Content);
        Assert.Contains("遗漏", messages[3].Content);
        Assert.Contains("JSON", messages[3].Content);
    }

    [Fact]
    public async Task TheModelIsCalledTwice_EvenWhenTheFirstRoundFindsNothing()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text(Findings(Finding("P1", "a.cs", 1, "补充发现"))));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal(2, model.Requests.Count);
        Assert.Equal("补充发现", Assert.Single(result.Findings).Issue);
    }

    [Fact]
    public async Task NoFindings_GiveTheNoFindingsText()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text("[]"));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Empty(result.Findings);
        Assert.Equal("没有发现问题", result.Summary);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n  ")]
    public async Task ABlankDiff_ReturnsAtOnce_WithoutCallingTheModel(string diff)
    {
        var model = new ScriptedChatModel();

        var result = await Create(model).ReviewAsync(diff, CancellationToken.None);

        Assert.Equal("没有需要审查的改动", result.Summary);
        Assert.Empty(result.Findings);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task ALongDiff_IsCutAt60000Characters_AndTheSummarySaysSo()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text("[]"));
        var diff = new string('a', 60000) + "TAIL";

        var result = await Create(model).ReviewAsync(diff, CancellationToken.None);

        var system = model.Requests[0].Messages[0].Content;
        Assert.DoesNotContain("TAIL", system);
        Assert.Contains(new string('a', 60000), system);
        Assert.Equal("没有发现问题\n\n（diff 超过 60000 字符，已截断，只审查了前 60000 个字符）", result.Summary);
    }

    [Fact]
    public async Task ADiffOfExactly60000Characters_IsNotCut()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text("[]"));

        var result = await Create(model).ReviewAsync(new string('a', 60000), CancellationToken.None);

        Assert.Equal("没有发现问题", result.Summary);
    }

    [Fact]
    public async Task TheTruncationNote_FollowsTheFindings()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text(Findings(Finding("P1", "a.cs", 1, "问题"))));

        var result = await Create(model).ReviewAsync(new string('a', 60001), CancellationToken.None);

        Assert.Equal("## P1\n- a.cs:1 问题（建议：改一下）\n\n（diff 超过 60000 字符，已截断，只审查了前 60000 个字符）", result.Summary);
    }

    [Fact]
    public async Task FindingsAreSorted_BySeverity_ThenFile_ThenLine()
    {
        var all = Findings(
            Finding("P1", "b.cs", 5, "e"),
            Finding("P1", "a.cs", 20, "d"),
            Finding("P1", "a.cs", 4, "c"),
            Finding("P1", "a.cs", null, "b"),
            Finding("P0", "z.cs", 1, "a"));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(all), ScriptedChatModel.Text(all));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal(new[] { "a", "b", "c", "d", "e" }, result.Findings.Select(finding => finding.Issue).ToArray());
    }

    [Fact]
    public async Task AFindingWithoutALine_OrWithoutASuggestion_IsWrittenWithoutThoseParts()
    {
        var reply = Findings(Finding("P1", "a.cs", null, "没有行号"), Finding("P1", "b.cs", 2, "没有建议", suggestion: ""));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply), ScriptedChatModel.Text(reply));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal("## P1\n- a.cs 没有行号（建议：改一下）\n- b.cs:2 没有建议", result.Summary);
    }

    [Fact]
    public async Task ASeverityWithoutFindings_HasNoHeading()
    {
        var reply = Findings(Finding("P0", "a.cs", 1, "严重"), Finding("P2", "a.cs", 2, "小问题"));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply), ScriptedChatModel.Text(reply));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.DoesNotContain("## P1", result.Summary);
        Assert.StartsWith("## P0\n", result.Summary);
        Assert.Contains("\n\n## P2\n", result.Summary);
    }

    [Fact]
    public async Task ABadReply_IsRepairedByTheRunner()
    {
        var model = new ScriptedChatModel(
            ScriptedChatModel.Text("我没有发现问题"),
            ScriptedChatModel.Text("[]"),
            ScriptedChatModel.Text("[]"));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal("没有发现问题", result.Summary);
        Assert.Equal(3, model.Requests.Count);
    }

    [Fact]
    public async Task ASeverityThatIsNotP0ToP2_IsInvalid_AndTwoBadRepliesThrow()
    {
        var bad = ScriptedChatModel.Text(Findings(Finding("P5", "a.cs", 1, "x")));
        var model = new ScriptedChatModel(bad, bad);

        await Assert.ThrowsAsync<StructuredOutputException>(() => Create(model).ReviewAsync(Diff, CancellationToken.None));
    }

    [Fact]
    public async Task AFindingWithoutFileOrIssue_IsInvalid()
    {
        var bad = ScriptedChatModel.Text("[{\"severity\":\"P1\",\"file\":\"\",\"issue\":\"x\"}]");
        var model = new ScriptedChatModel(bad, bad);

        await Assert.ThrowsAsync<StructuredOutputException>(() => Create(model).ReviewAsync(Diff, CancellationToken.None));
    }

    [Fact]
    public async Task TheFindingsKeepTheirFields()
    {
        var reply = Findings(Finding("P1", " a.cs ", 7, " 空引用 ", " 加判断 "));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(reply), ScriptedChatModel.Text(reply));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal(new ReviewFinding(ReviewSeverity.P1, "a.cs", 7, "空引用", "加判断"), Assert.Single(result.Findings));
    }

    [Fact]
    public async Task ACancelledToken_Throws()
    {
        using var source = new CancellationTokenSource();
        await source.CancelAsync();
        var model = new ScriptedChatModel(ScriptedChatModel.Text("[]"), ScriptedChatModel.Text("[]"));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Create(model).ReviewAsync(Diff, source.Token));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new CodeReviewWorkflow(null!, new PromptLibrary(null, Defaults)));
        Assert.Throws<ArgumentNullException>(() => new CodeReviewWorkflow(new ScriptedChatModel(), null!));
    }

    [Fact]
    public async Task AFindingWithoutSeverity_IsAskedAgain_InsteadOfBecomingP0()
    {
        var withoutSeverity = "[{\"file\":\"a.cs\",\"line\":3,\"issue\":\"小问题\",\"suggestion\":\"改\"}]";
        var valid = Findings(Finding("P2", "a.cs", 3, "小问题"));
        var model = new ScriptedChatModel(ScriptedChatModel.Text(withoutSeverity), ScriptedChatModel.Text(valid), ScriptedChatModel.Text(valid));

        var result = await Create(model).ReviewAsync(Diff, CancellationToken.None);

        Assert.Equal(new[] { ReviewSeverity.P2 }, result.Findings.Select(finding => finding.Severity).ToArray());
        Assert.Contains("severity", model.Requests[1].Messages[^1].Content);
    }
}
