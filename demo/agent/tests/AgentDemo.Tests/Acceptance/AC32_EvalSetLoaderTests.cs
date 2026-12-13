using AgentDemo.Core.Evaluation;
using AgentDemo.Core.Runtime;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-32")]
[Trait("Card", "L-64")]
public class AC32_EvalSetLoaderTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private const string FullSet = """
        {
          "name": "basic",
          "cases": [
            {
              "id": "case-a",
              "task": "读 a.txt 并总结",
              "workspaceFiles": { "a.txt": "hello" },
              "script": [
                { "tool_calls": [ { "id": "c1", "name": "read_file", "arguments": { "path": "a.txt" } } ] },
                { "content": "内容是 hello" }
              ],
              "expectedTrajectory": [ { "name": "read_file", "arguments": { "path": "a.txt" } } ],
              "trajectoryMode": "anyOrder",
              "mustContain": [ "hello" ],
              "referenceAnswer": "内容是 hello",
              "minSimilarity": 0.6,
              "useJudge": true,
              "expectedStatus": "Blocked"
            },
            { "id": "case-b", "task": "算 1+1" }
          ]
        }
        """;

    private static InvalidDataException Fails(string json) =>
        Assert.Throws<InvalidDataException>(() => EvalSetLoader.Parse(json, "x.json"));

    [Fact]
    public void AFullCase_IsReadWithEveryField()
    {
        var set = EvalSetLoader.Parse(FullSet, "basic.json");

        Assert.Equal("basic", set.Name);
        Assert.Equal(2, set.Cases.Count);
        var first = set.Cases[0];
        Assert.Equal(("case-a", "读 a.txt 并总结"), (first.Id, first.Task));
        Assert.Equal("hello", first.WorkspaceFiles["a.txt"]);
        Assert.Equal(2, first.Script!.Count);
        var expected = Assert.Single(first.ExpectedTrajectory);
        Assert.Equal("read_file", expected.Name);
        Assert.Equal("a.txt", expected.Arguments!["path"]!.GetValue<string>());
        Assert.Equal(TrajectoryMode.AnyOrder, first.TrajectoryMode);
        Assert.Equal(new[] { "hello" }, first.MustContain.ToArray());
        Assert.Equal("内容是 hello", first.ReferenceAnswer);
        Assert.Equal(0.6, first.MinSimilarity);
        Assert.True(first.UseJudge);
        Assert.Equal(RunStatus.Blocked, first.ExpectedStatus);
    }

    [Fact]
    public void ACaseWithOnlyIdAndTask_GetsTheDefaults()
    {
        var second = EvalSetLoader.Parse(FullSet, "basic.json").Cases[1];

        Assert.Empty(second.WorkspaceFiles);
        Assert.Null(second.Script);
        Assert.Empty(second.ExpectedTrajectory);
        Assert.Equal(TrajectoryMode.InOrder, second.TrajectoryMode);
        Assert.Empty(second.MustContain);
        Assert.Null(second.ReferenceAnswer);
        Assert.Null(second.MinSimilarity);
        Assert.False(second.UseJudge);
        Assert.Equal(RunStatus.Completed, second.ExpectedStatus);
    }

    [Theory]
    [InlineData("exact", TrajectoryMode.Exact)]
    [InlineData("InOrder", TrajectoryMode.InOrder)]
    [InlineData("ANYORDER", TrajectoryMode.AnyOrder)]
    public void TheTrajectoryMode_IgnoresCase(string text, TrajectoryMode expected)
    {
        var set = EvalSetLoader.Parse($$"""{"name":"n","cases":[{"id":"a","task":"t","trajectoryMode":"{{text}}"}]}""", "x.json");

        Assert.Equal(expected, set.Cases[0].TrajectoryMode);
    }

    [Fact]
    public void CommentsTrailingCommasAndUnknownProperties_AreAccepted()
    {
        var set = EvalSetLoader.Parse("""
            { // 注释
              "name": "n", "extra": 1,
              "cases": [ { "id": "a", "task": "t", "future": true, }, ],
            }
            """, "x.json");

        Assert.Single(set.Cases);
    }

    [Fact]
    public void AnEmptyCaseList_IsAValidSet()
    {
        Assert.Empty(EvalSetLoader.Parse("""{"name":"n","cases":[]}""", "x.json").Cases);
    }

    [Fact]
    public void AMissingCaseField_NamesTheCaseNumberAndTheField()
    {
        var error = Fails("""{"name":"n","cases":[{"id":"a","task":"t"},{"id":"b"}]}""");

        Assert.Equal("x.json：第 2 个用例（b）的 task 缺失或不是非空字符串", error.Message);
    }

    [Fact]
    public void AMissingId_LeavesOutTheIdInParentheses()
    {
        var error = Fails("""{"name":"n","cases":[{"task":"t"}]}""");

        Assert.Equal("x.json：第 1 个用例的 id 缺失或不是非空字符串", error.Message);
    }

    [Fact]
    public void ADuplicateId_ReportsTheSecondCase()
    {
        var error = Fails("""{"name":"n","cases":[{"id":"a","task":"t"},{"id":"a","task":"u"}]}""");

        Assert.Equal("x.json：第 2 个用例（a）的 id 重复", error.Message);
    }

    [Theory]
    [InlineData("""{"cases":[]}""", "name")]
    [InlineData("""{"name":" ","cases":[]}""", "name")]
    [InlineData("""{"name":"n"}""", "cases")]
    [InlineData("""{"name":"n","cases":{}}""", "cases")]
    public void ATopLevelProblem_NamesTheField(string json, string field)
    {
        var error = Fails(json);

        Assert.StartsWith("x.json：" + field + " ", error.Message);
    }

    [Theory]
    [InlineData("\"trajectoryMode\":\"sometimes\"", "trajectoryMode")]
    [InlineData("\"trajectoryMode\":\"1\"", "trajectoryMode")]
    [InlineData("\"trajectoryMode\":\"-1\"", "trajectoryMode")]
    [InlineData("\"trajectoryMode\":\"exact, inOrder\"", "trajectoryMode")]
    [InlineData("\"minSimilarity\":1.5", "minSimilarity")]
    [InlineData("\"minSimilarity\":\"high\"", "minSimilarity")]
    [InlineData("\"useJudge\":\"yes\"", "useJudge")]
    [InlineData("\"expectedStatus\":\"done\"", "expectedStatus")]
    [InlineData("\"expectedStatus\":\"1\"", "expectedStatus")]
    [InlineData("\"expectedStatus\":2", "expectedStatus")]
    [InlineData("\"mustContain\":\"hello\"", "mustContain")]
    [InlineData("\"mustContain\":[1]", "mustContain")]
    [InlineData("\"workspaceFiles\":{\"a.txt\":1}", "workspaceFiles")]
    [InlineData("\"script\":{}", "script")]
    [InlineData("\"expectedTrajectory\":[{\"arguments\":{}}]", "expectedTrajectory")]
    [InlineData("\"expectedTrajectory\":[{\"name\":\"t\",\"arguments\":3}]", "expectedTrajectory")]
    public void AnInvalidOptionalField_NamesTheCaseAndTheField(string property, string field)
    {
        var error = Fails("{\"name\":\"n\",\"cases\":[{\"id\":\"a\",\"task\":\"t\"," + property + "}]}");

        Assert.StartsWith("x.json：第 1 个用例（a）的 " + field + " ", error.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("not json")]
    [InlineData("[]")]
    public void NotAJsonObject_IsReported(string json)
    {
        var error = Fails(json);

        Assert.StartsWith("x.json：", error.Message);
    }

    [Fact]
    public void Load_ReadsAFile_AndNamesTheFileInErrors()
    {
        var good = Path.Combine(_workspace.Root, "good.json");
        var bad = Path.Combine(_workspace.Root, "bad.json");
        File.WriteAllText(good, FullSet);
        File.WriteAllText(bad, """{"name":"n","cases":[{"id":"a"}]}""");

        Assert.Equal("basic", EvalSetLoader.Load(good).Name);
        Assert.Contains(bad, Assert.Throws<InvalidDataException>(() => EvalSetLoader.Load(bad)).Message);
        Assert.Throws<FileNotFoundException>(() => EvalSetLoader.Load(Path.Combine(_workspace.Root, "none.json")));
        Assert.Throws<FileNotFoundException>(() => EvalSetLoader.Load(Path.Combine(_workspace.Root, "no-such-dir", "none.json")));
    }

    [Fact]
    public void Filter_KeepsTheOrderOfTheSet_AndNullMeansAll()
    {
        var set = EvalSetLoader.Parse("""{"name":"n","cases":[{"id":"a","task":"t"},{"id":"b","task":"t"},{"id":"c","task":"t"}]}""", "x.json");

        Assert.Equal(new[] { "a", "c" }, EvalSetLoader.Filter(set, ["c", "a"]).Select(item => item.Id).ToArray());
        Assert.Equal(3, EvalSetLoader.Filter(set, null).Count);
        Assert.Equal(3, EvalSetLoader.Filter(set, []).Count);
    }

    [Fact]
    public void Filter_AnUnknownId_ListsTheAvailableOnes()
    {
        var set = EvalSetLoader.Parse("""{"name":"n","cases":[{"id":"a","task":"t"},{"id":"b","task":"t"}]}""", "x.json");

        var error = Assert.Throws<ArgumentException>(() => EvalSetLoader.Filter(set, ["zzz"]));

        Assert.Contains("zzz", error.Message);
        Assert.Contains("a、b", error.Message);
    }
}
