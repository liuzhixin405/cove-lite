using AgentDemo.Core.Coding;
using AgentDemo.Core.Memory;
using AgentDemo.Core.Planning;
using AgentDemo.Core.Prompts;
using AgentDemo.Core.Reasoning;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// Every prompt template that the code asks for is shipped in <c>agent/prompts</c> and takes exactly the variables the code passes
/// (a missing file or variable only shows when the command runs, card C-26).
/// </summary>
[Trait("AC", "AC-38")]
[Trait("Card", "C-26")]
public class AC38_ShippedPromptsTests
{
    private static readonly PromptLibrary Prompts = new(RepoPaths.PromptsDirectory, new Dictionary<string, string>());

    public static TheoryData<string, string[]> TemplatesAndTheirVariables() => new()
    {
        { LlmPlanner.PlannerTemplateName, ["goal", "constraints"] },
        { LlmPlanner.ReplannerTemplateName, ["goal", "constraints", "plan", "failure"] },
        { DeepResearchWorkflow.QueryTemplateName, ["question", "gaps", "max_queries"] },
        { DeepResearchWorkflow.ReflectionTemplateName, ["question", "evidence"] },
        { DeepResearchWorkflow.ReportTemplateName, ["question", "evidence"] },
        { MemoryExtractor.TemplateName, ["conversation"] },
        { CodeReviewWorkflow.ReviewerTemplateName, ["diff"] },
        { "cot", [] },
        { "roles/critic", [] }
    };

    [Theory]
    [MemberData(nameof(TemplatesAndTheirVariables))]
    public void TheTemplate_Exists_AndUsesEveryVariable(string templateName, string[] variableNames)
    {
        var values = variableNames.ToDictionary(name => name, name => $"<<{name} 的值>>");

        var rendered = Prompts.Get(templateName).Render(values);

        Assert.False(string.IsNullOrWhiteSpace(rendered));
        foreach (var name in variableNames)
        {
            Assert.Contains($"<<{name} 的值>>", rendered);
        }

        Assert.DoesNotContain("{{", rendered);
    }
}
