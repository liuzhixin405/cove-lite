using System.Text;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>Reads several workspace files in one call.</summary>
public sealed class ReadManyFilesTool : IAgentTool
{
    /// <summary>Most files one call may read.</summary>
    public const int MaxFiles = 20;

    /// <summary>Total characters returned when the caller does not ask for a limit.</summary>
    public const int DefaultMaxTotalCharacters = 60_000;

    /// <inheritdoc />
    public string Name => "read_many_files";

    /// <inheritdoc />
    public string Description => "Reads up to 20 text files at once. Each file is preceded by a '=== path ===' header.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "paths":{"type":"array","items":{"type":"string"},"description":"workspace-relative file paths (1 to 20)"},
          "max_total_chars":{"type":"integer","description":"maximum characters returned in total (default 60000)"}},
         "required":["paths"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <inheritdoc />
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var paths = arguments.GetStringList("paths");
        var maxTotalChars = arguments.GetOptionalInt("max_total_chars") ?? DefaultMaxTotalCharacters;

        if (paths.Count == 0)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "paths 不能为空");
        }

        if (paths.Count > MaxFiles)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, $"paths 最多 {MaxFiles} 个");
        }

        if (maxTotalChars < 1)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "max_total_chars 必须大于 0");
        }

        var builder = new StringBuilder();
        var totalChars = 0;
        var truncated = false;

        for (var i = 0; i < paths.Count; i++)
        {
            if (totalChars >= maxTotalChars && i > 0)
            {
                truncated = true;
                break;
            }

            var path = paths[i];
            if (i > 0)
            {
                builder.Append('\n');
            }
            builder.Append($"=== {path} ===\n");

            if (!context.Paths.TryResolve(path, out var fullPath, out var error))
            {
                builder.Append($"ERROR(PermissionDenied): {error}");
                continue;
            }

            if (!File.Exists(fullPath))
            {
                builder.Append($"ERROR(NotFound): 文件不存在: {path}");
                continue;
            }

            var content = await File.ReadAllTextAsync(fullPath, cancellationToken);
            var remaining = maxTotalChars - totalChars;

            if (content.Length > remaining)
            {
                builder.Append(content.AsSpan(0, remaining));
                totalChars += remaining;
                truncated = true;
            }
            else
            {
                builder.Append(content);
                totalChars += content.Length;
            }
        }

        if (truncated)
        {
            builder.Append('\n');
            builder.Append("…（已截断，超过 max_total_chars）");
        }

        return ToolResult.Ok(builder.ToString());
    }
}
