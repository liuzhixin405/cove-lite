using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentDemo.Core.Agents;

/// <summary>One role of a team (CrewAI Agent: role, goal, backstory, tools, delegation).</summary>
public sealed record TeamAgentDefinition
{
    /// <summary>Unique name; tasks refer to it.</summary>
    public string Name { get; init; } = "";

    /// <summary>What the agent is (for example "研究员").</summary>
    public string Role { get; init; } = "";

    /// <summary>What the agent tries to achieve.</summary>
    public string Goal { get; init; } = "";

    /// <summary>Background that shapes how the agent works.</summary>
    public string Backstory { get; init; } = "";

    /// <summary>Names of the tools the agent may use (least privilege); every name must be a known tool.</summary>
    public IReadOnlyList<string> Tools { get; init; } = [];

    /// <summary>Whether the agent may hand work to other agents.</summary>
    public bool AllowDelegation { get; init; }

    /// <summary>Name of the model tier the agent uses (for example <c>fast</c>); empty for the default.</summary>
    public string Profile { get; init; } = "";
}

/// <summary>One task of a team (CrewAI Task: description, expected output, agent, context).</summary>
public sealed record TeamTaskDefinition
{
    /// <summary>Unique id; other tasks refer to it in <see cref="Context"/>.</summary>
    public string Id { get; init; } = "";

    /// <summary>What to do.</summary>
    public string Description { get; init; } = "";

    /// <summary>What the result must look like.</summary>
    public string ExpectedOutput { get; init; } = "";

    /// <summary>Name of the agent that does the task.</summary>
    public string Agent { get; init; } = "";

    /// <summary>Ids of the tasks whose results this task needs.</summary>
    public IReadOnlyList<string> Context { get; init; } = [];
}

/// <summary>A team: agents, the tasks they do, and how the tasks are run.</summary>
public sealed record TeamDefinition
{
    /// <summary>The process that runs the tasks one after another in dependency order.</summary>
    public const string SequentialProcess = "sequential";

    /// <summary>The process in which a manager model decides which agent does what.</summary>
    public const string HierarchicalProcess = "hierarchical";

    /// <summary>The roles.</summary>
    public IReadOnlyList<TeamAgentDefinition> Agents { get; init; } = [];

    /// <summary>The tasks.</summary>
    public IReadOnlyList<TeamTaskDefinition> Tasks { get; init; } = [];

    /// <summary><see cref="SequentialProcess"/> or <see cref="HierarchicalProcess"/>.</summary>
    public string Process { get; init; } = SequentialProcess;

    /// <summary>Name of the manager in the hierarchical process; <c>null</c> for <c>manager</c>.</summary>
    public string? Manager { get; init; }

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Reads a team from JSON (property names in camelCase, any case accepted); invalid JSON throws <see cref="InvalidDataException"/>.</summary>
    public static TeamDefinition FromJson(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<TeamDefinition>(json, SerializerOptions)
                ?? throw new InvalidDataException("团队定义为空");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"团队定义不是有效的 JSON：{exception.Message}", exception);
        }
    }
}
