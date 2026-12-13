using AgentDemo.Core.Prompts;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Safety;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// AC-20, second review (2026-12-13): <see cref="RunResult.TaskRefused"/> tells a refused task apart from a plan that stopped
/// because the guard refused one of its steps. The chat and the experiences use it; before, a plan stopped at a refused step was
/// stored as if the user's line had been refused.
/// </summary>
[Trait("AC", "AC-20")]
[Trait("Card", "C-16")]
public class AC20_TaskRefusedTests : IDisposable
{
    private const string RefusedWord = "危险";

    private readonly RuntimeHarness _harness = new();

    public AC20_TaskRefusedTests()
    {
        _harness.InputGuard = new WordGuard(RefusedWord);
    }

    public void Dispose() => _harness.Dispose();

    /// <summary>Refuses every input that contains its word.</summary>
    private sealed class WordGuard(string word) : IInputGuard
    {
        public Task<GuardVerdict> CheckAsync(string input, CancellationToken cancellationToken) =>
            Task.FromResult(input.Contains(word, StringComparison.Ordinal) ? GuardVerdict.Block("word") : GuardVerdict.Allow());
    }

    private Task<RunResult> RunPlanAsync(ScriptedChatModel model, string task)
    {
        var dependencies = _harness.CreateDependencies(model);
        var prompts = new PromptLibrary(RepoPaths.PromptsDirectory, new Dictionary<string, string>());
        return new PlanRunner(dependencies, new AgentRuntime(dependencies), prompts).RunAsync(new RunRequest { Task = task }, CancellationToken.None);
    }

    [Fact]
    public async Task ARefusedTask_IsTaskRefused()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("不会被调用"));

        var result = await _harness.RunAsync(model, "做一件" + RefusedWord + "的事");

        Assert.Equal(RunStatus.Blocked, result.Status);
        Assert.True(result.TaskRefused);
    }

    [Fact]
    public async Task ARefusedPlanTask_IsTaskRefused()
    {
        var model = new ScriptedChatModel(ScriptedChatModel.Text("不会被调用"));

        var result = await RunPlanAsync(model, "做一件" + RefusedWord + "的事");

        Assert.Equal(RunStatus.Blocked, result.Status);
        Assert.True(result.TaskRefused);
        Assert.Empty(model.Requests);
    }

    [Fact]
    public async Task APlanStoppedAtARefusedStep_IsBlocked_ButNotTaskRefused()
    {
        var plan = $$"""{"steps":[{"id":"1","description":"做{{RefusedWord}}的操作"}]}""";
        var model = new ScriptedChatModel(ScriptedChatModel.Text(plan));

        var result = await RunPlanAsync(model, "整理需求");

        Assert.Equal(RunStatus.Blocked, result.Status);
        Assert.False(result.TaskRefused);
        Assert.StartsWith("step_1", result.StopReason);
        Assert.Single(model.Requests);
    }

    [Fact]
    public async Task ACompletedRun_IsNotTaskRefused()
    {
        var result = await _harness.RunAsync(new ScriptedChatModel(ScriptedChatModel.Text("好的")), "做事");

        Assert.Equal(RunStatus.Completed, result.Status);
        Assert.False(result.TaskRefused);
    }
}
