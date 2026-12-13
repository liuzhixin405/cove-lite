using System.Text.Json.Nodes;
using AgentDemo.Core.Models;

namespace AgentDemo.Core.Tools;

/// <summary>
/// Makes one of the original <see cref="ITool"/> implementations (read, write, edit, search, note)
/// usable as an <see cref="IAgentTool"/>, with sandboxed paths and structured results.
/// </summary>
public sealed class LegacyToolAdapter : IAgentTool
{
    private readonly ITool _legacyTool;

    /// <summary>Wraps <paramref name="legacyTool"/> under a new name and schema.</summary>
    public LegacyToolAdapter(ITool legacyTool, string name, string description, JsonObject parametersSchema, ToolRisk risk)
    {
        _legacyTool = legacyTool;
        Name = name;
        Description = description;
        ParametersSchema = parametersSchema;
        Risk = risk;
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <inheritdoc />
    public string Description { get; }

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; }

    /// <inheritdoc />
    public ToolRisk Risk { get; }

    /// <summary>
    /// The five wrapped tools: <c>read_file</c>, <c>write_file</c>, <c>edit_lines</c>, <c>search_files</c>, <c>note</c>.
    /// </summary>
    public static IReadOnlyList<IAgentTool> CreateDefaults() =>
    [
        new LegacyToolAdapter(
            new ReadTool(),
            "read_file",
            "Reads a text file. Output lines are prefixed with their line number.",
            Schema("""
                {"type":"object","properties":{
                  "path":{"type":"string","description":"workspace-relative file path"},
                  "start_line":{"type":"integer","description":"first line to read (1-based)"},
                  "line_count":{"type":"integer","description":"number of lines to read"}},
                 "required":["path"]}
                """),
            ToolRisk.ReadOnly),
        new LegacyToolAdapter(
            new WriteTool(),
            "write_file",
            "Creates or overwrites a file with the given content.",
            Schema("""
                {"type":"object","properties":{
                  "path":{"type":"string","description":"workspace-relative file path"},
                  "content":{"type":"string","description":"complete new file content"}},
                 "required":["path","content"]}
                """),
            ToolRisk.Write),
        new LegacyToolAdapter(
            new EditTool(),
            "edit_lines",
            "Edits a file by line numbers: replace lines start..end (1-based, inclusive) or insert after a line.",
            Schema("""
                {"type":"object","properties":{
                  "path":{"type":"string","description":"workspace-relative file path"},
                  "content":{"type":"string","description":"new text for the lines (empty deletes the replaced lines)"},
                  "start":{"type":"integer","description":"first line to replace"},
                  "end":{"type":"integer","description":"last line to replace"},
                  "after":{"type":"integer","description":"insert after this line (0 = at the top)"}},
                 "required":["path","content"]}
                """),
            ToolRisk.Write),
        new LegacyToolAdapter(
            new SearchTool(),
            "search_files",
            "Searches files for lines matching a regular expression.",
            Schema("""
                {"type":"object","properties":{
                  "pattern":{"type":"string","description":"regular expression"},
                  "path":{"type":"string","description":"file or directory to search (default: workspace root)"}},
                 "required":["pattern"]}
                """),
            ToolRisk.ReadOnly),
        new LegacyToolAdapter(
            new NoteTool(),
            "note",
            "Records a short note for yourself.",
            Schema("""
                {"type":"object","properties":{"content":{"type":"string","description":"the note"}},"required":["content"]}
                """),
            ToolRisk.ReadOnly)
    ];

    /// <inheritdoc />
    public async Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var action = new AgentAction { Type = _legacyTool.ActionType };

        var mapError = MapArguments(arguments, context, action);
        if (mapError != null)
        {
            return mapError;
        }

        var result = await _legacyTool.ExecuteAsync(action, cancellationToken);

        if (result.Success)
        {
            var output = result.Output ?? "";

            if (_legacyTool.ActionType == "search" && !string.IsNullOrEmpty(output))
            {
                output = ToWorkspaceRelativeSearchOutput(output, context.Paths.Root);
            }

            var affectedFiles = result.AffectedFiles
                .Select(file => context.Paths.ToRelative(file))
                .ToList();
            return ToolResult.Ok(output, affectedFiles);
        }

        var errorKind = result.Error != null && result.Error.Contains("not found", StringComparison.OrdinalIgnoreCase)
            ? ToolErrorKind.NotFound
            : ToolErrorKind.Failed;
        return ToolResult.Fail(errorKind, result.Error ?? "Unknown error");
    }

    private ToolResult? MapArguments(ToolArguments arguments, ToolContext context, AgentAction action)
    {
        try
        {
            switch (_legacyTool.ActionType)
            {
                case "read":
                {
                    var pathValue = arguments.GetRequiredString("path");
                    if (!context.Paths.TryResolve(pathValue, out var resolvedPath, out var pathError))
                    {
                        return ToolResult.Fail(ToolErrorKind.PermissionDenied, pathError);
                    }
                    action.Path = resolvedPath;
                    action.StartLine = arguments.GetOptionalInt("start_line");
                    action.LineCount = arguments.GetOptionalInt("line_count");
                    break;
                }
                case "write":
                {
                    var pathValue = arguments.GetRequiredString("path");
                    if (!context.Paths.TryResolve(pathValue, out var resolvedPath, out var pathError))
                    {
                        return ToolResult.Fail(ToolErrorKind.PermissionDenied, pathError);
                    }
                    action.Path = resolvedPath;
                    action.Content = arguments.GetRequiredString("content");
                    break;
                }
                case "edit":
                {
                    var pathValue = arguments.GetRequiredString("path");
                    if (!context.Paths.TryResolve(pathValue, out var resolvedPath, out var pathError))
                    {
                        return ToolResult.Fail(ToolErrorKind.PermissionDenied, pathError);
                    }
                    action.Path = resolvedPath;
                    action.Content = arguments.GetRequiredString("content");

                    var start = arguments.GetOptionalInt("start");
                    var end = arguments.GetOptionalInt("end");
                    var after = arguments.GetOptionalInt("after");

                    if (start.HasValue && end.HasValue && !after.HasValue)
                    {
                        action.Parameters["start"] = start.Value;
                        action.Parameters["end"] = end.Value;
                        action.Parameters["mode"] = "replace";
                    }
                    else if (!start.HasValue && !end.HasValue && after.HasValue)
                    {
                        action.Parameters["after"] = after.Value;
                        action.Parameters["mode"] = "insert";
                    }
                    else
                    {
                        return ToolResult.Fail(ToolErrorKind.InvalidArguments,
                            "edit_lines 需要 start+end（替换）或 after（插入）其中一种");
                    }

                    break;
                }
                case "search":
                {
                    action.Pattern = arguments.GetRequiredString("pattern");
                    var searchPath = arguments.GetOptionalString("path");
                    var searchRoot = context.WorkspaceRoot;
                    if (searchPath != null)
                    {
                        if (!context.Paths.TryResolve(searchPath, out var resolvedPath, out var pathError))
                        {
                            return ToolResult.Fail(ToolErrorKind.PermissionDenied, pathError);
                        }
                        searchRoot = resolvedPath;
                    }

                    // The search walks the path as written (so the results keep paths inside the workspace) and does not
                    // descend into links. A search root reached through a link to the workspace ("mirror") still contains the
                    // data directory, as "mirror/<data directory>": where it is below the search root is worked out from the
                    // real locations of both.
                    string excludedDirectory;
                    try
                    {
                        excludedDirectory = DataDirectoryBelow(searchRoot, context);
                    }
                    catch (IOException exception)
                    {
                        return ToolResult.Fail(ToolErrorKind.PermissionDenied, $"无法解析搜索路径：{exception.Message}");
                    }

                    action.Path = searchRoot;
                    action.Parameters[SearchTool.ExcludedDirectoryParameter] = excludedDirectory;
                    break;
                }
                case "note":
                {
                    action.Content = arguments.GetRequiredString("content");
                    break;
                }
            }

            return null;
        }
        catch (ToolArgumentException exception)
        {
            return ToolResult.Fail(ToolErrorKind.InvalidArguments, exception.Message);
        }
    }

    /// <summary>
    /// The data directory as the search below <paramref name="searchRoot"/> meets it: <paramref name="searchRoot"/> plus the
    /// place of the real data directory inside the real search root, or the data directory itself when it is not below the
    /// search root at all.
    /// </summary>
    private static string DataDirectoryBelow(string searchRoot, ToolContext context)
    {
        var realSearchRoot = context.Paths.ToRealPath(searchRoot);
        var realDataDirectory = context.Paths.ToRealPath(context.DataDirectory);
        var relativeDataDirectory = Path.GetRelativePath(realSearchRoot, realDataDirectory);
        var isBelowTheSearchRoot = !Path.IsPathRooted(relativeDataDirectory)
            && relativeDataDirectory != ".."
            && !relativeDataDirectory.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        return isBelowTheSearchRoot ? Path.GetFullPath(Path.Combine(searchRoot, relativeDataDirectory)) : context.DataDirectory;
    }

    private static string ToWorkspaceRelativeSearchOutput(string output, string workspaceRoot)
    {
        // A root directory such as D:\ already ends with its separator.
        var rootPrefixWithSep = Path.EndsInDirectorySeparator(workspaceRoot) ? workspaceRoot : workspaceRoot + Path.DirectorySeparatorChar;
        return string.Join("\n", output.Split('\n')
            .Select(line =>
            {
                // TryResolve accepts the workspace in any case on Windows ("d:/ws/sub"), so the prefix is compared the same way.
                if (line.StartsWith(rootPrefixWithSep, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    var rest = line.Substring(rootPrefixWithSep.Length);
                    var colonIndex = rest.IndexOf(':');
                    if (colonIndex < 0)
                    {
                        return rest;
                    }
                    // Only Windows separates with \; on Linux and macOS a \ is part of the file name.
                    var pathPart = rest.Substring(0, colonIndex).Replace(Path.DirectorySeparatorChar, '/');
                    return pathPart + rest.Substring(colonIndex);
                }
                return line;
            }));
    }

    private static JsonObject Schema(string json) => JsonNode.Parse(json)!.AsObject();
}
