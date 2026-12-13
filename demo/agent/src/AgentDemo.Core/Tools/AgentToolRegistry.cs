using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools;

/// <summary>Holds the tools an agent may use and renders them for the model.</summary>
public sealed class AgentToolRegistry
{
    private readonly Dictionary<string, IAgentTool> _tools = new(StringComparer.Ordinal);

    /// <summary>Adds a tool. Throws <see cref="InvalidOperationException"/> when the name is already registered.</summary>
    public void Register(IAgentTool tool)
    {
        if (_tools.ContainsKey(tool.Name))
        {
            throw new InvalidOperationException($"Tool '{tool.Name}' is already registered.");
        }
        _tools[tool.Name] = tool;
    }

    /// <summary>Looks a tool up by name (exact match).</summary>
    public bool TryGet(string name, out IAgentTool tool) => _tools.TryGetValue(name, out tool!);

    /// <summary>All tools sorted by name (ordinal).</summary>
    public IReadOnlyList<IAgentTool> All =>
        _tools.Values.OrderBy(tool => tool.Name, StringComparer.Ordinal).ToList();

    /// <summary>Specs of all tools sorted by name (ordinal), for native function calling.</summary>
    public IReadOnlyList<Llm.ToolSpec> GetSpecs() =>
        All.Select(tool => new Llm.ToolSpec(tool.Name, tool.Description, tool.ParametersSchema)).ToList();

    /// <summary>
    /// A registry with only the named tools. Throws <see cref="ArgumentException"/> listing the names
    /// that are not registered.
    /// </summary>
    public AgentToolRegistry Subset(IEnumerable<string> names)
    {
        var missingNames = names.Where(name => !_tools.ContainsKey(name)).ToList();
        if (missingNames.Count > 0)
        {
            throw new ArgumentException($"Unknown tool names: {string.Join(", ", missingNames)}");
        }

        var subset = new AgentToolRegistry();
        foreach (var name in names)
        {
            subset._tools[name] = _tools[name];
        }
        return subset;
    }

    /// <summary>
    /// Text catalog of the tools for the JSON action protocol: per tool the line <c>- name: description</c>
    /// followed by <c>  参数: p1 (type, 必填|可选) - description; p2 ...</c>.
    /// </summary>
    public string RenderCatalogForJsonProtocol()
    {
        var lines = new List<string>();
        foreach (var tool in All)
        {
            lines.Add($"- {tool.Name}: {tool.Description}");
            lines.Add($"  参数: {FormatParameters(tool.ParametersSchema)}");
        }
        return string.Join("\n", lines);
    }

    private static string FormatParameters(JsonObject schema)
    {
        if (schema["properties"] is not JsonObject properties || properties.Count == 0)
        {
            return "无";
        }

        var requiredNames = new HashSet<string>(
            schema["required"] is JsonArray requiredArray
                ? requiredArray.OfType<JsonNode>().Select(node => node.GetValue<string>())
                : Enumerable.Empty<string>());

        var parts = new List<string>();
        foreach (var property in properties)
        {
            var parameterName = property.Key;
            var parameterNode = property.Value;
            var parameterType = parameterNode?["type"]?.GetValue<string>() ?? "unknown";
            var isRequired = requiredNames.Contains(parameterName) ? "必填" : "可选";
            var parameterDescription = parameterNode?["description"]?.GetValue<string>();

            var part = $"{parameterName} ({parameterType}, {isRequired})";
            if (!string.IsNullOrEmpty(parameterDescription))
            {
                part += $" - {parameterDescription}";
            }
            parts.Add(part);
        }
        return string.Join("; ", parts);
    }
}
