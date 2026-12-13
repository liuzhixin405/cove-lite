using AgentDemo.Core.Engine;
using AgentDemo.Core.Models;
using AgentDemo.Core.Tools;
using AgentDemo.Core.Services;
using Xunit;

namespace AgentDemo.Tests;

public class AgentLoopTests
{
    [Fact]
    public async Task RunAsync_DoneAction_StopsLoop()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"done\",\"content\":\"all done\"}";
        });

        Assert.True(state.IsCompleted);
        Assert.Equal(1, state.CurrentStep);
        Assert.Equal(1, state.TotalActions);
        Assert.False(state.IsRunning);
    }

    [Fact]
    public async Task RunAsync_MultipleActions_ThenDone()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);
        var callCount = 0;

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            callCount++;
            if (callCount <= 2)
                return "{\"action\":\"note\",\"content\":\"step " + callCount + "\"}";
            return "{\"action\":\"done\",\"content\":\"finished\"}";
        });

        Assert.True(state.IsCompleted);
        Assert.Equal(3, state.CurrentStep);
        Assert.Equal(3, state.TotalActions);
    }

    [Fact]
    public async Task RunAsync_StopsWhenDoneActionReturned()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);
        var callCount = 0;

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            callCount++;
            if (callCount < 3)
                return "{\"action\":\"note\",\"content\":\"still going\"}";
            return "{\"action\":\"done\",\"content\":\"finished\"}";
        });

        Assert.True(state.IsCompleted);
        Assert.Equal(3, state.CurrentStep);
    }

    [Fact]
    public async Task RunAsync_EmptyResponse_StopsLoop()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "";
        });

        Assert.False(state.IsCompleted);
        Assert.Equal(1, state.CurrentStep);
    }

    [Fact]
    public async Task RunAsync_InvalidJson_ReturnsFailure()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);
        var callCount = 0;

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            callCount++;
            if (callCount == 1)
                return "not valid json";
            return "{\"action\":\"done\",\"content\":\"recovered\"}";
        });

        Assert.True(state.IsCompleted);
        Assert.Equal(2, state.CurrentStep);
    }

    [Fact]
    public async Task ProcessActionAsync_DoneAction_ReturnsDoneResult()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);

        var result = await loop.ProcessActionAsync("{\"action\":\"done\",\"content\":\"finished\"}");

        Assert.IsType<DoneResult>(result);
        var done = (DoneResult)result;
        Assert.Equal("finished", done.Output);
    }

    [Fact]
    public async Task ProcessActionAsync_UnknownAction_ReturnsFailure()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);

        var result = await loop.ProcessActionAsync("{\"action\":\"unknown_tool\"}");

        Assert.IsType<ActionFailure>(result);
        var failure = (ActionFailure)result;
        Assert.Contains("Unknown action type", failure.Error);
    }

    [Fact]
    public async Task ProcessActionAsync_NoteAction_ReturnsSuccess()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);

        var result = await loop.ProcessActionAsync("{\"action\":\"note\",\"content\":\"a note\"}");

        Assert.IsType<ActionSuccess>(result);
    }
    [Fact]
    public async Task RunAsync_PublishesEvents_ForStepStartSuccessAndCompletion()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);

        await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"done\",\"content\":\"test\"}";
        });

        // Should have step_start, action_end (done), step_end, completion
        Assert.Contains(events, e => e.Type == "step_start");
        Assert.Contains(events, e => e.Type == "action_end" && e.Data.TryGetValue("status", out var s) && s?.ToString() == "done");
        Assert.Contains(events, e => e.Type == "step_end");
        Assert.Contains(events, e => e.Type == "completion");
    }

    [Fact]
    public async Task RunAsync_PublishesEvents_ForActionFailure()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);
        var callCount = 0;

        await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            callCount++;
            if (callCount == 1)
                return "{\"action\":\"unknown_tool\"}";
            return "{\"action\":\"done\",\"content\":\"done\"}";
        });

        Assert.Contains(events, e => e.Type == "action_end" && e.Data.TryGetValue("status", out var s) && s?.ToString() == "failure");
    }

    [Fact]
    public async Task RunAsync_PublishesEvents_ForDoneAction()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry);
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);

        await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"done\",\"content\":\"finished\"}";
        });

        Assert.Contains(events, e => e.Type == "action_end" && e.Data.TryGetValue("status", out var s) && s?.ToString() == "done");
        Assert.Contains(events, e => e.Type == "completion" && e.Data.TryGetValue("completed", out var c) && c is true);
    }

    [Fact]
    public async Task RunAsync_PublishesEvents_ForContextCompression()
    {
        var registry = ToolRegistry.CreateDefault();
        var config = new AgentDemo.Core.Models.AgentConfig
        {
            ContextWindowTokens = 100,
            CompressionThreshold = 0.5
        };
        var mockModel = new MockModel();
        var contextManager = new ContextManager(config, mockModel);
        var history = new ConversationHistory();
        history.AddTurn("first turn " + new string('a', 120), "first answer " + new string('b', 120));
        var loop = new AgentLoop(registry, contextManager: contextManager, conversationHistory: history);
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);

        var callCount = 0;
        await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            callCount++;
            return callCount < 3
                ? "{\"action\":\"note\",\"content\":\"still going\"}"
                : "{\"action\":\"done\",\"content\":\"finished\"}";
        }, taskDescription: "Summarise the workspace");

        // The history outgrows the window on step 1, so it is compressed once and the
        // summary replaces it; later steps start from the short version instead of
        // asking for the same summary again.
        Assert.Single(events, e => e.Type == "context_compression");
        Assert.Equal(1, mockModel.CompressionCalls);
        Assert.Equal(1, history.Count);
        Assert.Contains("Summary", history.BuildHistoryString());
    }

    [Fact]
    public async Task RunAsync_WithoutConversationHistory_DoesNotCompressOrThrow()
    {
        var registry = ToolRegistry.CreateDefault();
        var config = new AgentDemo.Core.Models.AgentConfig
        {
            ContextWindowTokens = 100,
            CompressionThreshold = 0.5
        };
        var mockModel = new MockModel();
        var loop = new AgentLoop(registry, contextManager: new ContextManager(config, mockModel));
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"done\",\"content\":\"finished\"}";
        }, taskDescription: new string('x', 200));

        // Nothing to compress without a history, and the loop must not fail on it.
        Assert.True(state.IsCompleted);
        Assert.Null(state.ErrorMessage);
        Assert.DoesNotContain(events, e => e.Type == "context_compression");
        Assert.Equal(0, mockModel.CompressionCalls);
    }
}

/// <summary>
/// Mock model for testing context compression.
/// </summary>
public class MockModel : AgentDemo.Core.Interfaces.IAgentModel
{
    /// <summary>Number of compression (single-argument) completions requested.</summary>
    public int CompressionCalls { get; private set; }

    public Task<string> CompleteAsync(string prompt, CancellationToken cancellationToken = default)
    {
        CompressionCalls++;
        return Task.FromResult("Summary: task completed.");
    }

    public Task<string> CompleteAsync(string prompt, string? history, CancellationToken cancellationToken = default)
        => Task.FromResult("Summary: task completed.");

    public Task<T> CompleteStructuredAsync<T>(string prompt, CancellationToken cancellationToken = default) where T : class
        => throw new NotImplementedException();

    public Task<bool> IsAvailableAsync() => Task.FromResult(true);

    public Task<int?> GetContextWindowTokensAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<int?>(100);
}
