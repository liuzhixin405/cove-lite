using AgentDemo.Core.Configuration;
using AgentDemo.Core.Safety;
using AgentDemo.Core.Tools;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-21")]
[Trait("Card", "L-16")]
public class AC21_ApprovalPolicyTests
{
    private static readonly ToolArguments NoArguments = ToolArguments.Parse("{}");

    private static ApprovalPolicy Policy(bool autoApprove = false, params ApprovalRule[] rules) =>
        new(new ApprovalOptions { Rules = [.. rules] }, autoApprove);

    [Fact]
    public void ReadOnlyTool_WithoutRule_IsAllowed()
    {
        Assert.Equal(ApprovalDecision.Allow, Policy().Decide("read_file", ToolRisk.ReadOnly, NoArguments));
    }

    [Theory]
    [InlineData(ToolRisk.Write)]
    [InlineData(ToolRisk.Execute)]
    [InlineData(ToolRisk.External)]
    public void RiskyTool_WithoutRule_UsesDefaultAsk(ToolRisk risk)
    {
        Assert.Equal(ApprovalDecision.Ask, Policy().Decide("some_tool", risk, NoArguments));
    }

    [Fact]
    public void Defaults_ComeFromOptionsPerRisk()
    {
        var options = new ApprovalOptions
        {
            DefaultForWrite = ApprovalDecision.Allow,
            DefaultForExecute = ApprovalDecision.Deny,
            DefaultForExternal = ApprovalDecision.Ask
        };
        var policy = new ApprovalPolicy(options, autoApprove: false);

        Assert.Equal(ApprovalDecision.Allow, policy.Decide("write_file", ToolRisk.Write, NoArguments));
        Assert.Equal(ApprovalDecision.Deny, policy.Decide("run_command", ToolRisk.Execute, NoArguments));
        Assert.Equal(ApprovalDecision.Ask, policy.Decide("remote", ToolRisk.External, NoArguments));
    }

    [Fact]
    public void DenyRule_RefusesWithoutAsking()
    {
        var policy = Policy(rules: new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Deny });

        Assert.Equal(ApprovalDecision.Deny, policy.Decide("run_command", ToolRisk.Execute, NoArguments));
    }

    [Fact]
    public void Rule_CanAlsoRestrictAReadOnlyTool()
    {
        var policy = Policy(rules: new ApprovalRule { Tool = "read_file", Decision = ApprovalDecision.Ask });

        Assert.Equal(ApprovalDecision.Ask, policy.Decide("read_file", ToolRisk.ReadOnly, NoArguments));
    }

    [Fact]
    public void ArgumentContains_OnlyMatchesWhenArgumentsContainTheText()
    {
        var policy = Policy(rules:
        [
            new ApprovalRule { Tool = "run_command", ArgumentContains = "git push", Decision = ApprovalDecision.Deny },
            new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Allow }
        ]);

        Assert.Equal(ApprovalDecision.Deny, policy.Decide("run_command", ToolRisk.Execute, ToolArguments.Parse("""{"command":"Git Push origin"}""")));
        Assert.Equal(ApprovalDecision.Allow, policy.Decide("run_command", ToolRisk.Execute, ToolArguments.Parse("""{"command":"git status"}""")));
    }

    [Fact]
    public void FirstMatchingRuleWins()
    {
        var policy = Policy(rules:
        [
            new ApprovalRule { Tool = "write_file", Decision = ApprovalDecision.Allow },
            new ApprovalRule { Tool = "write_file", Decision = ApprovalDecision.Deny }
        ]);

        Assert.Equal(ApprovalDecision.Allow, policy.Decide("write_file", ToolRisk.Write, NoArguments));
    }

    [Fact]
    public void RuleForAnotherTool_DoesNotApply()
    {
        var policy = Policy(rules: new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Deny });

        Assert.Equal(ApprovalDecision.Ask, policy.Decide("write_file", ToolRisk.Write, NoArguments));
        Assert.Equal(ApprovalDecision.Ask, policy.Decide("Run_Command", ToolRisk.Execute, NoArguments));
    }

    [Fact]
    public void AutoApprove_TurnsAskIntoAllowButKeepsDeny()
    {
        var policy = Policy(autoApprove: true, new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Deny });

        Assert.Equal(ApprovalDecision.Allow, policy.Decide("write_file", ToolRisk.Write, NoArguments));
        Assert.Equal(ApprovalDecision.Deny, policy.Decide("run_command", ToolRisk.Execute, NoArguments));
    }

    [Fact]
    public void AllowAlways_StopsAskingForThatToolOnly()
    {
        var policy = Policy();

        policy.RememberAllowAlways("write_file");

        Assert.Equal(ApprovalDecision.Allow, policy.Decide("write_file", ToolRisk.Write, NoArguments));
        Assert.Equal(ApprovalDecision.Ask, policy.Decide("replace_text", ToolRisk.Write, NoArguments));
    }

    [Fact]
    public void AllowAlways_DoesNotOverrideDeny()
    {
        var policy = Policy(rules: new ApprovalRule { Tool = "run_command", Decision = ApprovalDecision.Deny });

        policy.RememberAllowAlways("run_command");

        Assert.Equal(ApprovalDecision.Deny, policy.Decide("run_command", ToolRisk.Execute, NoArguments));
    }
}
