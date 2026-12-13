using AgentDemo.Core.Prompts;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-37")]
[Trait("Card", "L-11")]
public class AC37_SystemPromptBuilderTests
{
    [Fact]
    public void Build_OnlyRole_HasOnlyRoleSection()
    {
        var prompt = new SystemPromptBuilder().WithRole("  你是编码助手。  ").Build();

        Assert.Equal("# 角色与目标\n你是编码助手。", prompt);
    }

    [Fact]
    public void Build_AllSections_AreInFixedOrderWithFormatting()
    {
        var prompt = new SystemPromptBuilder()
            .WithExperiences(["上次忘了跑测试"])
            .WithMemories(["用户喜欢中文"])
            .WithProjectInstructions("用 dotnet test 检查")
            .WithExamples(["用户：读 a.txt\n助手：调用 read_file", "示例二"])
            .WithProcess(["理解任务", "动手", "检查"])
            .WithConstraints(["只改工作区", "不删文件"])
            .WithTools("可以调用工具。")
            .WithRole("你是编码助手。")
            .Build();

        const string expected =
            "# 角色与目标\n你是编码助手。\n\n" +
            "# 工具\n可以调用工具。\n\n" +
            "# 约束\n- 只改工作区\n- 不删文件\n\n" +
            "# 工作流程\n1. 理解任务\n2. 动手\n3. 检查\n\n" +
            "# 示例\n## 示例 1\n用户：读 a.txt\n助手：调用 read_file\n\n## 示例 2\n示例二\n\n" +
            "# 项目说明\n用 dotnet test 检查\n\n" +
            "# 相关记忆\n- 用户喜欢中文\n\n" +
            "# 过往经验\n- 上次忘了跑测试";
        Assert.Equal(expected, prompt);
    }

    [Fact]
    public void Build_BlankItemsAndEmptySections_AreOmitted()
    {
        var prompt = new SystemPromptBuilder()
            .WithRole("角色")
            .WithTools("   ")
            .WithConstraints(["", "  ", "规则 "])
            .WithProcess(["", "第一步"])
            .WithMemories([])
            .WithProjectInstructions(null)
            .Build();

        Assert.Equal("# 角色与目标\n角色\n\n# 约束\n- 规则\n\n# 工作流程\n1. 第一步", prompt);
    }

    [Fact]
    public void Build_SameSectionTwice_LastCallWins()
    {
        var prompt = new SystemPromptBuilder()
            .WithRole("旧角色")
            .WithRole("新角色")
            .WithConstraints(["旧规则"])
            .WithConstraints(["新规则"])
            .Build();

        Assert.Equal("# 角色与目标\n新角色\n\n# 约束\n- 新规则", prompt);
    }

    [Fact]
    public void Build_WithoutRole_Throws()
    {
        Assert.Throws<InvalidOperationException>(() => new SystemPromptBuilder().WithTools("x").Build());
        Assert.Throws<InvalidOperationException>(() => new SystemPromptBuilder().WithRole("  ").Build());
    }
}
