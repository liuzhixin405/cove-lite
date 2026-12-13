using AgentDemo.Core.Evaluation;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-32")]
[Trait("Card", "L-65")]
public class AC32_EvalReportWriterTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static CaseResult Case(string id, bool passed, double? similarity = null, int? judge = null, string judgeStatus = "not_used") => new()
    {
        Id = id,
        Passed = passed,
        RunStatus = "Completed",
        TrajectoryOk = passed,
        Similarity = similarity,
        JudgeScore = judge,
        JudgeStatus = judgeStatus,
        DurationMs = 120,
        PromptTokens = 100,
        CompletionTokens = 20,
        Trajectory = ["read_file"],
        Failures = passed ? [] : ["缺少 hello"]
    };

    private static EvalReport Report(params CaseResult[] cases) =>
        new() { SetName = "basic", At = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero), Cases = cases };

    [Fact]
    public void WriteJson_ThenReadJson_GivesTheSameReport()
    {
        var path = Path.Combine(_workspace.Root, "reports", "r.json");
        var report = Report(Case("a", true, 0.8, 4, "scored"), Case("b", false));

        EvalReportWriter.WriteJson(report, path);
        var read = EvalReportWriter.ReadJson(path);

        Assert.Equal(report.SetName, read.SetName);
        Assert.Equal(report.At, read.At);
        Assert.Equal(report.Cases.Count, read.Cases.Count);
        Assert.Equal(report.Cases[0], read.Cases[0] with { Trajectory = report.Cases[0].Trajectory, Failures = report.Cases[0].Failures });
        Assert.Equal(0.5, read.PassRate, 10);
        Assert.Equal(new[] { "缺少 hello" }, read.Cases[1].Failures.ToArray());
    }

    [Fact]
    public void TheJsonFile_IsCamelCaseIndentedWithPassRate_AndKeepsChinese()
    {
        var path = Path.Combine(_workspace.Root, "r.json");

        EvalReportWriter.WriteJson(Report(Case("a", false)), path);

        var text = File.ReadAllText(path);
        Assert.Contains("\"setName\": \"basic\"", text);
        Assert.Contains("\"passRate\": 0", text);
        Assert.Contains("缺少 hello", text);
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]);
    }

    [Fact]
    public void WriteJson_ReplacesAnExistingFile()
    {
        var path = Path.Combine(_workspace.Root, "r.json");
        File.WriteAllText(path, new string('x', 5000));

        EvalReportWriter.WriteJson(Report(Case("a", true)), path);

        Assert.Equal("a", EvalReportWriter.ReadJson(path).Cases[0].Id);
    }

    [Fact]
    public void ReadJson_ABrokenFile_ThrowsWithThePath()
    {
        var path = Path.Combine(_workspace.Root, "r.json");
        File.WriteAllText(path, "{ nope");

        var error = Assert.Throws<InvalidDataException>(() => EvalReportWriter.ReadJson(path));

        Assert.Contains(path, error.Message);
    }

    [Fact]
    public void RenderTable_HasAHeader_OneLinePerCase_AndASummary()
    {
        var table = EvalReportWriter.RenderTable(Report(
            Case("case-a", true, 0.8, 4, "scored"),
            Case("b", false),
            Case("c", true, judgeStatus: "judge_error")));

        var lines = table.Split('\n');
        Assert.Equal(5, lines.Length);
        Assert.StartsWith("用例", lines[0]);
        Assert.Matches(@"^用例 +\| 通过 +\| 轨迹 +\| 相似度 +\| 评审分 +\| 耗时ms +\| token$", lines[0]);
        Assert.Equal(new[] { "case-a", "是", "是", "0.80", "4", "120", "120" }, Cells(lines[1]));
        Assert.Equal(new[] { "b", "否", "否", "-", "-", "120", "120" }, Cells(lines[2]));
        Assert.Equal(new[] { "c", "是", "是", "-", "judge_error", "120", "120" }, Cells(lines[3]));
        Assert.Equal("通过率 2/3 = 66.7%", lines[4]);
    }

    [Fact]
    public void RenderTable_ColumnsLineUp_AlsoWithChineseIds()
    {
        var table = EvalReportWriter.RenderTable(Report(Case("读文件", true), Case("abcdef", true)));

        var lines = table.Split('\n');
        var separatorColumns = lines.Take(3).Select(line => line.IndexOf(" | ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(DisplayWidth("读文件") > DisplayWidth("abcdef") ? DisplayWidth("读文件") : DisplayWidth("abcdef"), DisplayWidth(lines[0][..separatorColumns[0]]));
        Assert.Equal(DisplayWidth(lines[0][..separatorColumns[0]]), DisplayWidth(lines[1][..separatorColumns[1]]));
        Assert.Equal(DisplayWidth(lines[0][..separatorColumns[0]]), DisplayWidth(lines[2][..separatorColumns[2]]));
    }

    private static string[] Cells(string line) =>
        line.Split(" | ").Select(cell => cell.Trim()).ToArray();

    private static int DisplayWidth(string text) => text.Sum(character => character > 0x2E80 ? 2 : 1);

    [Fact]
    public void RenderTable_AnEmptyReport_StillHasAHeaderAndASummary()
    {
        var lines = EvalReportWriter.RenderTable(Report()).Split('\n');

        Assert.Equal(2, lines.Length);
        Assert.Equal("通过率 0/0 = 0.0%", lines[1]);
    }
}

[Trait("AC", "AC-32")]
[Trait("Card", "L-65")]
public class AC32_BaselineComparerTests
{
    private static CaseResult Case(string id, bool passed, double? similarity = null) =>
        new() { Id = id, Passed = passed, Similarity = similarity };

    private static EvalReport Report(params CaseResult[] cases) => new() { SetName = "basic", Cases = cases };

    private static EvalReport TenCases(int passed) =>
        Report(Enumerable.Range(1, 10).Select(index => Case("c" + index, index <= passed)).ToArray());

    [Fact]
    public void ADropAboveTheThreshold_IsARegression()
    {
        var comparison = BaselineComparer.Compare(TenCases(9), TenCases(8), 0.05);

        Assert.True(comparison.Regressed);
        Assert.Equal(-0.1, comparison.PassRateDelta, 10);
        Assert.Equal(new[] { "c9" }, comparison.WorsenedCases.ToArray());
        Assert.Empty(comparison.ImprovedCases);
    }

    [Fact]
    public void ADropOfExactlyTheThreshold_IsNotARegression()
    {
        var comparison = BaselineComparer.Compare(TenCases(9), TenCases(8), 0.1);

        Assert.False(comparison.Regressed);
    }

    [Fact]
    public void ABetterReport_IsNotARegression_AndListsTheImprovedCases()
    {
        var comparison = BaselineComparer.Compare(TenCases(8), TenCases(9), 0.05);

        Assert.False(comparison.Regressed);
        Assert.Equal(0.1, comparison.PassRateDelta, 10);
        Assert.Equal(new[] { "c9" }, comparison.ImprovedCases.ToArray());
        Assert.Empty(comparison.WorsenedCases);
    }

    [Fact]
    public void ASimilarityDropAboveTheThreshold_WorsensTheCase_ButDoesNotDecideTheRegression()
    {
        var baseline = Report(Case("a", true, 0.9), Case("b", true, 0.9));
        var current = Report(Case("a", true, 0.7), Case("b", true, 0.88));

        var comparison = BaselineComparer.Compare(baseline, current, 0.05);

        Assert.False(comparison.Regressed);
        Assert.Equal(new[] { "a" }, comparison.WorsenedCases.ToArray());
    }

    [Fact]
    public void CasesInOnlyOneReport_AreNeitherWorsenedNorImproved()
    {
        var baseline = Report(Case("a", true), Case("gone", true));
        var current = Report(Case("a", true), Case("new", false));

        var comparison = BaselineComparer.Compare(baseline, current, 0.05);

        Assert.Empty(comparison.WorsenedCases);
        Assert.Empty(comparison.ImprovedCases);
    }

    [Fact]
    public void TheListsKeepTheOrderOfTheCurrentReport()
    {
        var baseline = Report(Case("a", true), Case("b", true), Case("c", true));
        var current = Report(Case("c", false), Case("b", true), Case("a", false));

        var comparison = BaselineComparer.Compare(baseline, current, 0.05);

        Assert.Equal(new[] { "c", "a" }, comparison.WorsenedCases.ToArray());
    }

    [Fact]
    public void EmptyReports_AreNotARegression()
    {
        var comparison = BaselineComparer.Compare(Report(), Report(), 0.05);

        Assert.False(comparison.Regressed);
        Assert.Equal(0, comparison.PassRateDelta);
    }

    [Fact]
    public void NullReports_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => BaselineComparer.Compare(null!, Report(), 0.05));
        Assert.Throws<ArgumentNullException>(() => BaselineComparer.Compare(Report(), null!, 0.05));
    }
}
