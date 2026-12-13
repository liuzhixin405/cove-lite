namespace AgentDemo.Core.Tools;

/// <summary>
/// Registry that maps action types to tool implementations.
/// Tool dispatch system.
/// </summary>
public class ToolRegistry
{
    private readonly Dictionary<string, ITool> _tools = new(StringComparer.OrdinalIgnoreCase);

    public void Register(ITool tool)
    {
        _tools[tool.ActionType] = tool;
    }

    public bool TryGet(string actionType, out ITool? tool)
    {
        return _tools.TryGetValue(actionType, out tool);
    }

    public IEnumerable<string> RegisteredTypes => _tools.Keys;

    /// <summary>
    /// Creates a registry pre-loaded with all built-in tools.
    /// </summary>
    public static ToolRegistry CreateDefault()
    {
        var registry = new ToolRegistry();
        registry.Register(new SearchTool());
        registry.Register(new ReadTool());
        registry.Register(new NoteTool());
        registry.Register(new EditTool());
        registry.Register(new WriteTool());
        registry.Register(new DoneTool());
        return registry;
    }
}
