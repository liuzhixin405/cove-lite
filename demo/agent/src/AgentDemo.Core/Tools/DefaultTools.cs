using AgentDemo.Core.Tools.Builtin;

namespace AgentDemo.Core.Tools;

/// <summary>The tools the agent has by default.</summary>
public static class DefaultTools
{
    /// <summary>
    /// A registry with the five wrapped original tools (<c>read_file</c>, <c>write_file</c>, <c>edit_lines</c>,
    /// <c>search_files</c>, <c>note</c>) and the built-in <c>list_dir</c>, <c>read_many_files</c>, <c>replace_text</c>
    /// and <c>calculator</c>.
    /// </summary>
    public static AgentToolRegistry CreateRegistry()
    {
        var registry = new AgentToolRegistry();
        foreach (var tool in LegacyToolAdapter.CreateDefaults())
        {
            registry.Register(tool);
        }

        registry.Register(new ListDirTool());
        registry.Register(new ReadManyFilesTool());
        registry.Register(new ReplaceTextTool());
        registry.Register(new CalculatorTool());
        return registry;
    }
}
