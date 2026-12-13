using AgentDemo.Core.Hitl;

namespace AgentDemo.Cli;

/// <summary>Talks to the user through a text reader and writer (the console in the real program).</summary>
public sealed class ConsoleUserInteraction : IUserInteraction
{
    private readonly TextReader _input;
    private readonly TextWriter _output;

    /// <summary>Creates the interaction.</summary>
    public ConsoleUserInteraction(TextReader input, TextWriter output)
    {
        _input = input;
        _output = output;
    }

    /// <summary>
    /// Shows the request and reads the answer: <c>y</c> allows, <c>a</c> always allows, anything else
    /// (including the end of the input) refuses, so an unattended run never gets permission by accident.
    /// </summary>
    public async Task<ApprovalAnswer> RequestApprovalAsync(ApprovalRequest request, CancellationToken cancellationToken)
    {
        await _output.WriteLineAsync($"需要批准：{request.ToolName}（风险：{request.Risk}）");
        await _output.WriteLineAsync(request.Summary);
        await _output.WriteAsync("[y]允许 / [n]拒绝 / [a]总是允许：");
        await _output.FlushAsync();

        var line = await ReadLineAsync(cancellationToken);
        return line?.Trim().ToLowerInvariant() switch
        {
            "y" or "yes" => ApprovalAnswer.Allow,
            "a" or "always" => ApprovalAnswer.AllowAlways,
            _ => ApprovalAnswer.Deny
        };
    }

    /// <summary>Asks a free-form question; the end of the input gives an empty answer.</summary>
    public async Task<string> AskAsync(string question, CancellationToken cancellationToken)
    {
        await _output.WriteAsync(question + " ");
        await _output.FlushAsync();
        return await ReadLineAsync(cancellationToken) ?? "";
    }

    /// <summary>Shows a message.</summary>
    public void Notify(string message)
    {
        _output.WriteLine(message);
    }

    /// <summary>Reads a line; Console.In does not watch the token while it waits, so WaitAsync ends the wait on cancellation.</summary>
    private Task<string?> ReadLineAsync(CancellationToken cancellationToken) =>
        _input.ReadLineAsync(cancellationToken).AsTask().WaitAsync(cancellationToken);
}
