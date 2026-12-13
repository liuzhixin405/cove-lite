using System.Text;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>Lists the direct children of a workspace directory.</summary>
public sealed class ListDirTool : IAgentTool
{
    /// <summary>
    /// Directory names that are never listed. The agent's data directory is not listed either, whatever its configured name
    /// (<see cref="WorkspacePathResolver.IsInsideProtectedDirectory"/>).
    /// </summary>
    public static readonly IReadOnlyList<string> HiddenDirectoryNames = [".git", "bin", "obj", ".agent"];

    /// <summary>Entries listed when the caller does not ask for a number.</summary>
    public const int DefaultMaxEntries = 200;

    /// <inheritdoc />
    public string Name => "list_dir";

    /// <inheritdoc />
    public string Description => "Lists the files and subdirectories of a directory (directories end with '/').";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "path":{"type":"string","description":"workspace-relative directory (default: .)"},
          "max_entries":{"type":"integer","description":"maximum entries to list (default 200)"}}}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <inheritdoc />
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var path = arguments.GetOptionalString("path") ?? ".";
        var maxEntries = arguments.GetOptionalInt("max_entries") ?? DefaultMaxEntries;

        if (maxEntries < 1)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, "max_entries 必须大于 0");
        }

        if (!context.Paths.TryResolve(path, out var fullPath, out var error))
        {
            return ToolResult.Fail(ToolErrorKind.PermissionDenied, error);
        }

        if (File.Exists(fullPath))
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, $"'{path}' 是文件，不是目录");
        }

        if (!Directory.Exists(fullPath))
        {
            return ToolResult.Fail(ToolErrorKind.NotFound, $"目录不存在: {path}");
        }

        // Ignoring case like search_files and the knowledge base: ".GIT" and "Bin" are the same directories on Windows.
        var hiddenSet = new HashSet<string>(HiddenDirectoryNames, StringComparer.OrdinalIgnoreCase);
        var entries = new List<string>();

        foreach (var directory in Directory.EnumerateDirectories(fullPath))
        {
            var name = Path.GetFileName(directory);
            if (!hiddenSet.Contains(name) && !context.Paths.IsInsideProtectedDirectory(Path.GetFullPath(directory)))
            {
                entries.Add(name + "/");
            }
        }

        foreach (var file in Directory.EnumerateFiles(fullPath))
        {
            entries.Add(Path.GetFileName(file));
        }

        entries.Sort(StringComparer.Ordinal);

        var omitted = 0;
        if (entries.Count > maxEntries)
        {
            omitted = entries.Count - maxEntries;
            entries = entries.Take(maxEntries).ToList();
        }

        var output = string.Join("\n", entries);

        if (omitted > 0)
        {
            if (output.Length > 0)
            {
                output += '\n';
            }
            output += $"…（还有 {omitted} 项未列出）";
        }

        return ToolResult.Ok(output);
    }
}
