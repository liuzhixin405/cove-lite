using AgentDemo.Core.Engine;
using AgentDemo.Core.Models;
using AgentDemo.Core.Tools;
using Xunit;

namespace AgentDemo.Tests;

public class AgentLoopTests
{
    [Fact]
    public async Task RunAsync_DoneAction_StopsLoop()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry, maxSteps: 10);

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
        var loop = new AgentLoop(registry, maxSteps: 10);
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
    public async Task RunAsync_MaxStepsReached_StopsWith()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry, maxSteps: 3);

        var state = await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"note\",\"content\":\"still going\"}";
        });

        Assert.False(state.IsCompleted);
        Assert.Equal(3, state.CurrentStep);
        Assert.Contains("Max steps", state.ErrorMessage);
    }

    [Fact]
    public async Task RunAsync_EmptyResponse_StopsLoop()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry, maxSteps: 10);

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
        var loop = new AgentLoop(registry, maxSteps: 10);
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
        var loop = new AgentLoop(registry, maxSteps: 10);
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);

        await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"note\",\"content\":\"test\"}";
        });

        // Should have step_start, action_end (success), step_end, completion
        Assert.Contains(events, e => e.Type == "step_start");
        Assert.Contains(events, e => e.Type == "action_end" && e.Data.TryGetValue("status", out var s) && s?.ToString() == "success");
        Assert.Contains(events, e => e.Type == "step_end");
        Assert.Contains(events, e => e.Type == "completion");
    }

    [Fact]
    public async Task RunAsync_PublishesEvents_ForActionFailure()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry, maxSteps: 10);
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
        var loop = new AgentLoop(registry, maxSteps: 10);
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
    public async Task RunAsync_PublishesEvents_ForMaxStepsReached()
    {
        var registry = ToolRegistry.CreateDefault();
        var loop = new AgentLoop(registry, maxSteps: 2);
        var events = new List<AgentDemo.Core.Models.AgentEvent>();
        loop.OnEvent = evt => events.Add(evt);

        await loop.RunAsync(async ct =>
        {
            await Task.CompletedTask;
            return "{\"action\":\"note\",\"content\":\"x\"}";
        });

        // Should have 2 step_start events, 2 action_end (success), 2 step_end, 1 completion
        Assert.Equal(2, events.Count(e => e.Type == "step_start"));
        Assert.Equal(2, events.Count(e => e.Type == "action_end"));
        Assert.Equal(2, events.Count(e => e.Type == "step_end"));
        Assert.Single(events, e => e.Type == "completion");
    }
}
