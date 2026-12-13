namespace AgentDemo.Core.Prompts;

/// <summary>
/// Assembles a system prompt from named sections in a fixed order
/// (FAQ "five parts of a good system prompt", chapter 1 context engineering).
/// </summary>
/// <remarks>
/// Output rules:
/// <list type="bullet">
/// <item>Section order and titles: <c># 角色与目标</c>, <c># 工具</c>, <c># 约束</c>, <c># 工作流程</c>, <c># 示例</c>,
/// <c># 项目说明</c>, <c># 相关记忆</c>, <c># 过往经验</c>.</item>
/// <item>Each section is its title line, a <c>\n</c>, then its body; sections are joined with <c>\n\n</c>.</item>
/// <item>Text sections (role, tools, project instructions) use the trimmed text as body.</item>
/// <item>List sections (constraints, memories, experiences) render each item as <c>- item</c>, one per line.</item>
/// <item>Process steps are numbered <c>1. </c>, <c>2. </c> ... one per line.</item>
/// <item>Examples render as <c>## 示例 1</c>, a <c>\n</c>, the trimmed example text; examples are joined with <c>\n\n</c>.</item>
/// <item>Items are trimmed; empty or whitespace-only items are ignored; a section with nothing left is omitted entirely.</item>
/// <item>Calling the same <c>With...</c> method again replaces that section.</item>
/// </list>
/// </remarks>
public sealed class SystemPromptBuilder
{
    private string? _roleAndGoal;
    private string? _toolSection;
    private IReadOnlyList<string>? _constraints;
    private IReadOnlyList<string>? _processSteps;
    private IReadOnlyList<string>? _examples;
    private string? _projectInstructions;
    private IReadOnlyList<string>? _memories;
    private IReadOnlyList<string>? _experiences;

    /// <summary>Sets the role and goal (required).</summary>
    public SystemPromptBuilder WithRole(string roleAndGoal)
    {
        _roleAndGoal = roleAndGoal.Trim();
        return this;
    }

    /// <summary>Sets the tool section: a short note for native tool calls, or the catalog for the JSON protocol.</summary>
    public SystemPromptBuilder WithTools(string toolSection)
    {
        _toolSection = toolSection.Trim();
        return this;
    }

    /// <summary>Sets the rules the agent must follow.</summary>
    public SystemPromptBuilder WithConstraints(IEnumerable<string> rules)
    {
        _constraints = FilterAndTrim(rules);
        return this;
    }

    /// <summary>Sets the working process steps.</summary>
    public SystemPromptBuilder WithProcess(IEnumerable<string> steps)
    {
        _processSteps = FilterAndTrim(steps);
        return this;
    }

    /// <summary>Sets example trajectories (few-shot).</summary>
    public SystemPromptBuilder WithExamples(IEnumerable<string> trajectories)
    {
        _examples = FilterAndTrim(trajectories);
        return this;
    }

    /// <summary>Sets the project instructions (AGENT.md); <c>null</c> or blank omits the section.</summary>
    public SystemPromptBuilder WithProjectInstructions(string? text)
    {
        _projectInstructions = text?.Trim();
        return this;
    }

    /// <summary>Sets recalled long-term memories.</summary>
    public SystemPromptBuilder WithMemories(IEnumerable<string> memories)
    {
        _memories = FilterAndTrim(memories);
        return this;
    }

    /// <summary>Sets lessons from past runs.</summary>
    public SystemPromptBuilder WithExperiences(IEnumerable<string> experiences)
    {
        _experiences = FilterAndTrim(experiences);
        return this;
    }

    /// <summary>Builds the prompt text.</summary>
    /// <exception cref="InvalidOperationException">No (non-blank) role was set.</exception>
    public string Build()
    {
        if (string.IsNullOrWhiteSpace(_roleAndGoal))
        {
            throw new InvalidOperationException("Role and goal is required.");
        }

        var sections = new List<string>();

        sections.Add("# 角色与目标\n" + _roleAndGoal);

        if (!string.IsNullOrWhiteSpace(_toolSection))
        {
            sections.Add("# 工具\n" + _toolSection);
        }

        if (_constraints is { Count: > 0 })
        {
            sections.Add("# 约束\n" + string.Join("\n", _constraints.Select(constraint => "- " + constraint)));
        }

        if (_processSteps is { Count: > 0 })
        {
            sections.Add("# 工作流程\n" + string.Join("\n", _processSteps.Select((step, index) => $"{index + 1}. {step}")));
        }

        if (_examples is { Count: > 0 })
        {
            var exampleBlocks = _examples.Select((example, index) => $"## 示例 {index + 1}\n{example}");
            sections.Add("# 示例\n" + string.Join("\n\n", exampleBlocks));
        }

        if (!string.IsNullOrWhiteSpace(_projectInstructions))
        {
            sections.Add("# 项目说明\n" + _projectInstructions);
        }

        if (_memories is { Count: > 0 })
        {
            sections.Add("# 相关记忆\n" + string.Join("\n", _memories.Select(memory => "- " + memory)));
        }

        if (_experiences is { Count: > 0 })
        {
            sections.Add("# 过往经验\n" + string.Join("\n", _experiences.Select(experience => "- " + experience)));
        }

        return string.Join("\n\n", sections);
    }

    private static IReadOnlyList<string> FilterAndTrim(IEnumerable<string> items)
    {
        return items.Select(item => item.Trim()).Where(item => !string.IsNullOrWhiteSpace(item)).ToList();
    }
}
