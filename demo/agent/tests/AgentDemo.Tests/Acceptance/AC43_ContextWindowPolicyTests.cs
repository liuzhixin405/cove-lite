using AgentDemo.Core.Llm;
using AgentDemo.Core.Memory;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-43")]
[Trait("Card", "L-30")]
public class AC43_ContextWindowPolicyTests
{
    private const string Summary = "用户在做计算器";

    private static ChatMessage Text(ChatRole role, int length) => new(role, new string('字', length));

    private static Task<string> FixedSummary(IReadOnlyList<ChatMessage> replaced, CancellationToken cancellationToken) =>
        Task.FromResult(Summary);

    [Fact]
    public void EstimateTokens_IsHalfTheCharactersRoundedUp_AtLeastOne_CountingToolCallArguments()
    {
        Assert.Equal(5, ContextWindowPolicy.EstimateTokens(Text(ChatRole.User, 10)));
        Assert.Equal(6, ContextWindowPolicy.EstimateTokens(Text(ChatRole.User, 11)));
        Assert.Equal(1, ContextWindowPolicy.EstimateTokens(Text(ChatRole.User, 0)));
        var withCall = ChatMessage.Assistant("ab", [new ToolCall("c1", "read_file", """{"path":"a"}""")]);
        Assert.Equal((2 + 12 + 1) / 2, ContextWindowPolicy.EstimateTokens(withCall));
    }

    [Fact]
    public async Task OverTheThreshold_KeepsTheSystemMessageAndTheLastFour_AndSummarisesTheRest()
    {
        var policy = new ContextWindowPolicy(1000, 0.8);
        var messages = new List<ChatMessage> { ChatMessage.System("规则") };
        messages.AddRange(Enumerable.Range(1, 8).Select(number => number % 2 == 1 ? ChatMessage.User(new string('问', 200)) : ChatMessage.Assistant(new string('答', 200))));
        var replaced = (IReadOnlyList<ChatMessage>?)null;

        var result = await policy.ApplyAsync(messages, (old, _) => { replaced = old; return Task.FromResult(Summary); }, CancellationToken.None);

        Assert.Equal(6, result.Count);
        Assert.Equal(ChatMessage.System("规则"), result[0]);
        Assert.Equal((ChatRole.User, ContextWindowPolicy.SummaryPrefix + Summary), (result[1].Role, result[1].Content));
        Assert.Equal(messages.Skip(5).ToArray(), result.Skip(2).ToArray());
        Assert.Equal(messages.Skip(1).Take(4).ToArray(), replaced!.ToArray());
    }

    [Fact]
    public async Task NotOverTheThreshold_ReturnsTheSameMessages_WithoutCallingTheSummary()
    {
        var policy = new ContextWindowPolicy(1000, 0.8);
        IReadOnlyList<ChatMessage> messages = [ChatMessage.System("规则"), Text(ChatRole.User, 1500), Text(ChatRole.Assistant, 100)];
        var called = false;

        var result = await policy.ApplyAsync(messages, (_, _) => { called = true; return Task.FromResult(Summary); }, CancellationToken.None);

        Assert.Same(messages, result);
        Assert.False(called);
    }

    [Fact]
    public async Task ExactlyAtTheThreshold_IsNotOver()
    {
        var policy = new ContextWindowPolicy(1000, 0.8);
        IReadOnlyList<ChatMessage> messages = [Text(ChatRole.User, 800), Text(ChatRole.Assistant, 800)];

        Assert.Same(messages, await policy.ApplyAsync(messages, FixedSummary, CancellationToken.None));
    }

    [Fact]
    public async Task AKeptToolMessage_PullsInTheAssistantMessageThatMadeTheCall()
    {
        var policy = new ContextWindowPolicy(1000, 0.5, keepRecentMessages: 2);
        var call = ChatMessage.Assistant("", [new ToolCall("c1", "read_file", "{}")]);
        var messages = new List<ChatMessage>
        {
            ChatMessage.System("规则"),
            Text(ChatRole.User, 400),
            Text(ChatRole.Assistant, 400),
            call,
            ChatMessage.ToolResult("c1", new string('果', 400)),
            Text(ChatRole.Assistant, 100)
        };

        var result = await policy.ApplyAsync(messages, FixedSummary, CancellationToken.None);

        Assert.Equal(5, result.Count);
        Assert.Equal(ChatRole.System, result[0].Role);
        Assert.StartsWith(ContextWindowPolicy.SummaryPrefix, result[1].Content);
        Assert.Equal(call, result[2]);
        Assert.Equal(ChatRole.Tool, result[3].Role);
        Assert.Equal(messages[5], result[4]);
    }

    [Fact]
    public async Task WithoutASystemMessage_TheSummaryComesFirst()
    {
        var policy = new ContextWindowPolicy(100, 0.5, keepRecentMessages: 1);
        var messages = new[] { Text(ChatRole.User, 100), Text(ChatRole.Assistant, 100), Text(ChatRole.User, 10) };

        var result = await policy.ApplyAsync(messages, FixedSummary, CancellationToken.None);

        Assert.Equal(2, result.Count);
        Assert.StartsWith(ContextWindowPolicy.SummaryPrefix, result[0].Content);
        Assert.Equal(messages[2], result[1]);
    }

    [Fact]
    public async Task NothingToSummarise_ReturnsTheMessagesAsTheyAre()
    {
        var policy = new ContextWindowPolicy(100, 0.1, keepRecentMessages: 4);
        IReadOnlyList<ChatMessage> messages = [ChatMessage.System("规则"), Text(ChatRole.User, 200), Text(ChatRole.Assistant, 200)];

        Assert.Same(messages, await policy.ApplyAsync(messages, FixedSummary, CancellationToken.None));
    }

    [Fact]
    public async Task TheSummaryIsAsked_OnlyForTheReplacedMessages_NeverForTheSystemMessage()
    {
        var policy = new ContextWindowPolicy(100, 0.1, keepRecentMessages: 1);
        IReadOnlyList<ChatMessage>? replaced = null;
        var messages = new[] { ChatMessage.System("规则"), Text(ChatRole.User, 100), Text(ChatRole.Assistant, 100), Text(ChatRole.User, 100) };

        await policy.ApplyAsync(messages, (old, _) => { replaced = old; return Task.FromResult(Summary); }, CancellationToken.None);

        Assert.Equal(new[] { messages[1], messages[2] }, replaced!.ToArray());
    }

    [Theory]
    [InlineData(0, 0.8, 4)]
    [InlineData(-5, 0.8, 4)]
    [InlineData(1000, 0, 4)]
    [InlineData(1000, 1.5, 4)]
    [InlineData(1000, 0.8, 0)]
    public void BadSettings_ThrowArgumentOutOfRange(int window, double threshold, int keep)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ContextWindowPolicy(window, threshold, keep));
    }

    [Fact]
    public async Task NullArguments_Throw()
    {
        var policy = new ContextWindowPolicy(1000, 0.8);

        await Assert.ThrowsAsync<ArgumentNullException>(() => policy.ApplyAsync(null!, FixedSummary, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => policy.ApplyAsync([], null!, CancellationToken.None));
    }
}
