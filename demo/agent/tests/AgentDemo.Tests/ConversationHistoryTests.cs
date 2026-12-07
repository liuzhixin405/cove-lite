using AgentDemo.Core.Services;
using Xunit;

namespace AgentDemo.Tests;

public class ConversationHistoryTests
{
    [Fact]
    public void AddTurn_IncreasesCount()
    {
        var history = new ConversationHistory();
        
        history.AddTurn("What is the weather?", "The weather is sunny.");
        
        Assert.Equal(1, history.Count);
        Assert.True(history.HasHistory);
    }

    [Fact]
    public void Clear_RemovesAllTurns()
    {
        var history = new ConversationHistory();
        history.AddTurn("First turn", "First response");
        history.AddTurn("Second turn", "Second response");
        
        history.Clear();
        
        Assert.Equal(0, history.Count);
        Assert.False(history.HasHistory);
    }

    [Fact]
    public void IsRelated_EmptyHistory_ReturnsFalse()
    {
        var history = new ConversationHistory();
        
        var result = history.IsRelated("Tell me about Python");
        
        Assert.False(result);
    }

    [Fact]
    public void IsRelated_SameTopic_ReturnsTrue()
    {
        var history = new ConversationHistory();
        history.AddTurn("Write a Python function to sort a list", "I'll create a Python sorting function.");
        
        var result = history.IsRelated("Now add error handling to that Python function");
        
        Assert.True(result);
    }

    [Fact]
    public void IsRelated_DifferentTopic_ReturnsFalse()
    {
        var history = new ConversationHistory();
        history.AddTurn("Write a Python function to sort a list", "I'll create a Python sorting function.");
        
        var result = history.IsRelated("What is the capital of France?");
        
        Assert.False(result);
    }

    [Fact]
    public void IsRelated_ContinuationIndicator_ReturnsTrue()
    {
        var history = new ConversationHistory();
        history.AddTurn("Create a file", "File created successfully.");
        
        var result = history.IsRelated("Continue with the next step");
        
        Assert.True(result);
    }

    [Fact]
    public void BuildHistoryString_FormatsCorrectly()
    {
        var history = new ConversationHistory();
        history.AddTurn("First question", "First answer");
        history.AddTurn("Second question", "Second answer");
        
        var result = history.BuildHistoryString();
        
        Assert.Contains("Turn 1:", result);
        Assert.Contains("User: First question", result);
        Assert.Contains("Agent: First answer", result);
        Assert.Contains("Turn 2:", result);
        Assert.Contains("User: Second question", result);
        Assert.Contains("Agent: Second answer", result);
    }

    [Fact]
    public void GetRecentTurns_LimitsResults()
    {
        var history = new ConversationHistory();
        for (int i = 0; i < 10; i++)
        {
            history.AddTurn($"Question {i}", $"Answer {i}");
        }
        
        var recent = history.GetRecentTurns(3);
        
        Assert.Equal(3, recent.Count);
        Assert.Equal("Question 9", recent[0].UserInput);
        Assert.Equal("Question 8", recent[1].UserInput);
        Assert.Equal("Question 7", recent[2].UserInput);
    }

    [Fact]
    public void IsRelated_KeywordOverlap_ReturnsTrue()
    {
        var history = new ConversationHistory();
        history.AddTurn("Implement a binary search algorithm", "I'll implement binary search.");
        
        var result = history.IsRelated("Optimize the binary search implementation");
        
        Assert.True(result);
    }

    [Fact]
    public void IsRelated_NoKeywordOverlap_ReturnsFalse()
    {
        var history = new ConversationHistory();
        history.AddTurn("Implement a binary search algorithm", "I'll implement binary search.");
        
        var result = history.IsRelated("Cook pasta for dinner");
        
        Assert.False(result);
    }
}
