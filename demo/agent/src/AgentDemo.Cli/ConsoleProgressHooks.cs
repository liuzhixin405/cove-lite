using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Cli;

/// <summary>Shows each tool call and its result while a run is going on.</summary>
public sealed class ConsoleProgressHooks : IAgentHooks
{
    private const int PreviewLength = 120;

    private static readonly JsonSerializerOptions ReadableJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly TextWriter _output;

    /// <summary>Creates hooks that write to <paramref name="output"/>.</summary>
    public ConsoleProgressHooks(TextWriter output)
    {
        _output = output;
    }

    /// <inheritdoc />
    public Task<ChatRequest> BeforeModelAsync(ChatRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(request);

    /// <inheritdoc />
    public Task AfterModelAsync(ChatResponse response, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    /// <inheritdoc />
    public Task<ToolResult?> BeforeToolAsync(ToolCall call, ToolContext context, CancellationToken cancellationToken)
    {
        _output.WriteLine($"→ {call.Name} {Preview(Readable(call.ArgumentsJson))}");
        return Task.FromResult<ToolResult?>(null);
    }

    /// <inheritdoc />
    public Task<ToolResult> AfterToolAsync(ToolCall call, ToolResult result, CancellationToken cancellationToken)
    {
        var outcome = result.Success ? "成功" : $"失败（{result.ErrorKind}）";
        _output.WriteLine($"← {call.Name} {outcome}：{Preview(result.Success ? result.Output : result.Error ?? "")}");
        return Task.FromResult(result);
    }

    private static string Preview(string text)
    {
        var singleLine = text.ReplaceLineEndings(" ");
        return singleLine.Length <= PreviewLength ? singleLine : singleLine[..PreviewLength] + "…";
    }

    /// <summary>
    /// The arguments as a person reads them: JSON escapes such as <c>\u6574</c> turned back into the characters. Text that is not
    /// valid JSON is shown as it is.
    /// </summary>
    private static string Readable(string argumentsJson)
    {
        try
        {
            var arguments = JsonNode.Parse(argumentsJson);
            return arguments == null ? argumentsJson : arguments.ToJsonString(ReadableJson);
        }
        catch (JsonException)
        {
            return argumentsJson;
        }
    }
}
