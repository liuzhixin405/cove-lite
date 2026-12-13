using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.A2a;

public static class AgentCardBuilder
{
    public const string AgentName = "AgentDemo";
    public const string GeneralSkillId = "general";

    public static AgentCard Build(A2aOptions options, string publicBaseUrl, IReadOnlyList<IAgentTool> exposedTools, string version)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(exposedTools);
        ArgumentException.ThrowIfNullOrWhiteSpace(publicBaseUrl);
        var card = new AgentCard
        {
            Name = AgentName,
            Description = string.IsNullOrWhiteSpace(options.Description) ? new A2aOptions().Description : options.Description,
            Version = version,
            SupportedInterfaces = [new AgentInterface { Url = publicBaseUrl.TrimEnd('/') + "/a2a", ProtocolBinding = A2aProtocol.JsonRpcBinding, ProtocolVersion = A2aProtocol.Version }],
            Capabilities = new AgentCapabilities { Streaming = false, PushNotifications = false },
            DefaultInputModes = ["text/plain"],
            DefaultOutputModes = ["text/plain"],
            Skills = [new AgentSkill { Id = GeneralSkillId, Name = "通用任务", Description = "回答问题、阅读和分析工作区里的文件", Tags = ["general"] }]
        };
        card.Skills.AddRange(exposedTools.Select(tool => new AgentSkill { Id = tool.Name, Name = tool.Name, Description = tool.Description, Tags = [tool.Risk.ToString().ToLowerInvariant()] }));
        if (!string.IsNullOrEmpty(options.ApiKey))
        {
            card.SecuritySchemes = new Dictionary<string, JsonObject>
            {
                ["apiKey"] = JsonNode.Parse("""{"apiKeySecurityScheme":{"location":"header","name":"X-API-Key"}}""")!.AsObject()
            };
            card.SecurityRequirements = JsonNode.Parse("""[{"schemes":{"apiKey":{"list":[]}}}]""")!.AsArray();
        }

        return card;
    }
}
