using System.Text.Json.Nodes;
using AgentDemo.Core.Evaluation;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-31")]
[Trait("Card", "L-62")]
public class AC31_TrajectoryMatcherTests
{
    private static ExpectedToolCall Want(string name, string? argumentsJson = null) =>
        new(name, argumentsJson == null ? null : JsonNode.Parse(argumentsJson)!.AsObject());

    private static ToolCallRecord Did(string name, string argumentsJson = "{}") =>
        new(name, argumentsJson, true, "", TimeSpan.Zero);

    private static ExpectedToolCall[] Expected(params string[] names) => names.Select(name => Want(name)).ToArray();

    private static ToolCallRecord[] Actual(params string[] names) => names.Select(name => Did(name)).ToArray();

    [Fact]
    public void TheSameCallsInTheSameOrder_MatchInEveryMode()
    {
        var expected = Expected("read", "edit", "test");
        var actual = Actual("read", "edit", "test");

        Assert.True(TrajectoryMatcher.ExactMatch(expected, actual));
        Assert.True(TrajectoryMatcher.InOrderMatch(expected, actual));
        Assert.True(TrajectoryMatcher.AnyOrderMatch(expected, actual));
    }

    [Fact]
    public void AnExtraCallInTheMiddle_BreaksExact_ButNotInOrder()
    {
        var expected = Expected("read", "edit", "test");
        var actual = Actual("read", "list", "edit", "test");

        Assert.False(TrajectoryMatcher.ExactMatch(expected, actual));
        Assert.True(TrajectoryMatcher.InOrderMatch(expected, actual));
        Assert.True(TrajectoryMatcher.AnyOrderMatch(expected, actual));
    }

    [Fact]
    public void AnotherOrder_BreaksInOrder_ButNotAnyOrder()
    {
        var expected = Expected("read", "edit", "test");
        var actual = Actual("test", "read", "edit");

        Assert.False(TrajectoryMatcher.ExactMatch(expected, actual));
        Assert.False(TrajectoryMatcher.InOrderMatch(expected, actual));
        Assert.True(TrajectoryMatcher.AnyOrderMatch(expected, actual));
    }

    [Fact]
    public void AMissingCall_BreaksEveryMode()
    {
        var expected = Expected("read", "edit", "test");
        var actual = Actual("read", "edit");

        Assert.False(TrajectoryMatcher.ExactMatch(expected, actual));
        Assert.False(TrajectoryMatcher.InOrderMatch(expected, actual));
        Assert.False(TrajectoryMatcher.AnyOrderMatch(expected, actual));
    }

    [Fact]
    public void AnyOrder_CountsRepeatedCallsAsAMultiset()
    {
        Assert.False(TrajectoryMatcher.AnyOrderMatch(Expected("read", "read"), Actual("read", "edit")));
        Assert.True(TrajectoryMatcher.AnyOrderMatch(Expected("read", "read"), Actual("read", "edit", "read")));
    }

    [Fact]
    public void InOrder_AlsoCountsRepeatedCalls()
    {
        Assert.False(TrajectoryMatcher.InOrderMatch(Expected("read", "read"), Actual("read", "edit")));
        Assert.True(TrajectoryMatcher.InOrderMatch(Expected("read", "read"), Actual("read", "edit", "read")));
    }

    [Fact]
    public void EmptyExpectation_IsAlwaysMetExceptByExactWhenThereAreRealCalls()
    {
        Assert.True(TrajectoryMatcher.ExactMatch([], []));
        Assert.False(TrajectoryMatcher.ExactMatch([], Actual("read")));
        Assert.True(TrajectoryMatcher.InOrderMatch([], Actual("read")));
        Assert.True(TrajectoryMatcher.AnyOrderMatch([], Actual("read")));
    }

    [Fact]
    public void ExpectedArguments_MustBeASubsetOfTheRealOnes()
    {
        var expected = new[] { Want("read_file", """{"path":"a.txt"}""") };

        Assert.True(TrajectoryMatcher.ExactMatch(expected, [Did("read_file", """{"path":"a.txt","limit":10}""")]));
        Assert.False(TrajectoryMatcher.ExactMatch(expected, [Did("read_file", """{"path":"b.txt"}""")]));
        Assert.False(TrajectoryMatcher.ExactMatch(expected, [Did("read_file", "{}")]));
    }

    [Fact]
    public void ArgumentValuesAreComparedByStructure_NotByText()
    {
        var expected = new[] { Want("t", """{"items":[1,2],"o":{"a":1,"b":2}}""") };

        Assert.True(TrajectoryMatcher.InOrderMatch(expected, [Did("t", """{"o":{"b":2,"a":1},"items":[1,2]}""")]));
        Assert.False(TrajectoryMatcher.InOrderMatch(expected, [Did("t", """{"o":{"a":1,"b":2},"items":[2,1]}""")]));
    }

    [Fact]
    public void RealArgumentsThatAreNotAnObject_NeverMeetAnExpectationWithArguments()
    {
        var expected = new[] { Want("t", """{"a":1}""") };

        Assert.False(TrajectoryMatcher.InOrderMatch(expected, [Did("t", "not json")]));
        Assert.True(TrajectoryMatcher.InOrderMatch([Want("t")], [Did("t", "not json")]));
    }

    [Fact]
    public void ToolNamesAreComparedExactly()
    {
        Assert.False(TrajectoryMatcher.ExactMatch(Expected("read_file"), Actual("Read_File")));
    }

    [Fact]
    public void PrecisionAndRecall_AreCountedFromThePairs()
    {
        var expected = Expected("read", "edit", "test");
        var actual = Actual("read", "list", "edit", "list");

        Assert.Equal(2.0 / 4.0, TrajectoryMatcher.Precision(expected, actual), 10);
        Assert.Equal(2.0 / 3.0, TrajectoryMatcher.Recall(expected, actual), 10);
    }

    [Fact]
    public void RepeatedRealCalls_CanOnlyBeUsedOnce()
    {
        Assert.Equal(1.0 / 3.0, TrajectoryMatcher.Precision(Expected("read"), Actual("read", "read", "read")), 10);
        Assert.Equal(1.0, TrajectoryMatcher.Recall(Expected("read"), Actual("read", "read", "read")), 10);
    }

    [Fact]
    public void EmptyCases_FollowTheDefinitions()
    {
        Assert.Equal(1.0, TrajectoryMatcher.Precision([], []), 10);
        Assert.Equal(0.0, TrajectoryMatcher.Precision(Expected("read"), []), 10);
        Assert.Equal(1.0, TrajectoryMatcher.Recall([], Actual("read")), 10);
        Assert.Equal(0.0, TrajectoryMatcher.Recall(Expected("read"), []), 10);
        Assert.Equal(0.0, TrajectoryMatcher.Precision([], Actual("read")), 10);
    }

    [Fact]
    public void UsedTool_FindsAToolByName()
    {
        var actual = Actual("read", "edit");

        Assert.True(TrajectoryMatcher.UsedTool(actual, "edit"));
        Assert.False(TrajectoryMatcher.UsedTool(actual, "test"));
        Assert.False(TrajectoryMatcher.UsedTool(actual, "Edit"));
        Assert.False(TrajectoryMatcher.UsedTool([], "edit"));
    }
}
