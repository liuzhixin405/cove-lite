using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// AC-38: Ctrl+C while <c>chat</c> waits for a line ends the chat at once with "not completed", even though the console reader does
/// not watch the cancellation token (D-20 ⑤).
/// </summary>
[Trait("AC", "AC-38")]
[Trait("Card", "C-26")]
public class AC38_ChatCancelTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose()
    {
        _workspace.Dispose();
    }

    /// <summary>Like <c>Console.In</c>: the read ignores the token and returns only when a line is typed (here: never).</summary>
    private sealed class NeverAnsweringReader : TextReader
    {
        private readonly TaskCompletionSource<string?> _neverTyped = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken) => new(_neverTyped.Task);

        public override Task<string?> ReadLineAsync() => _neverTyped.Task;
    }

    /// <summary>Records the output and completes <see cref="PromptShown"/> when the chat writes its prompt <c>"> "</c>.</summary>
    private sealed class PromptWatchingWriter : StringWriter
    {
        private readonly TaskCompletionSource _promptShown = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PromptShown => _promptShown.Task;

        public override void Write(string? value)
        {
            base.Write(value);
            if (value == "> ")
            {
                _promptShown.TrySetResult();
            }
        }

        public override Task WriteAsync(string? value)
        {
            Write(value);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task CtrlCWhileWaitingForALine_EndsTheChatAtOnce_AsNotCompleted()
    {
        var output = new PromptWatchingWriter();
        var app = new CliApp(new NeverAnsweringReader(), output, new AgentDemoOptions(), RepoPaths.PromptsDirectory);
        using var cancellation = new CancellationTokenSource();

        var chat = app.RunAsync(["chat", "--model-script", WriteScript("[]"), "--workspace", _workspace.Root], cancellation.Token);
        await output.PromptShown.WaitAsync(TimeSpan.FromSeconds(10));
        cancellation.Cancel();
        var finished = await Task.WhenAny(chat, Task.Delay(TimeSpan.FromSeconds(10)));

        Assert.Same(chat, finished);
        Assert.Equal(CliApp.ExitTaskNotCompleted, await chat);
        Assert.Contains("已取消", output.ToString());
    }

    private string WriteScript(string json)
    {
        var path = Path.Combine(_workspace.Root, "script.json");
        File.WriteAllText(path, json);
        return path;
    }
}
