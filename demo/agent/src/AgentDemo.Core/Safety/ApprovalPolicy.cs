using AgentDemo.Core.Configuration;
using AgentDemo.Core.Tools;

namespace AgentDemo.Core.Safety;

/// <summary>
/// Decides whether a tool call may run, must be confirmed by the user, or is refused
/// (chapter 13 human-in-the-loop / human-on-the-loop, chapter 18 tool restrictions).
/// </summary>
/// <remarks>
/// Decision steps:
/// <list type="number">
/// <item>The first rule in <see cref="ApprovalOptions.Rules"/> whose <c>Tool</c> equals the tool name (ordinal) and,
/// when <c>ArgumentContains</c> is set, whose text occurs in <see cref="ToolArguments.ToCanonicalJson"/>
/// (ordinal, case-insensitive) gives the decision.</item>
/// <item>Without a matching rule: <see cref="ToolRisk.ReadOnly"/> → Allow; Write, Execute and External → the matching
/// <c>DefaultFor...</c> option.</item>
/// <item>An <see cref="ApprovalDecision.Ask"/> becomes <see cref="ApprovalDecision.Allow"/> when auto-approve is on
/// or the user chose "always allow" for this tool. <see cref="ApprovalDecision.Deny"/> is never changed.</item>
/// </list>
/// </remarks>
public sealed class ApprovalPolicy
{
    private readonly ApprovalOptions _options;
    private readonly bool _autoApprove;
    private readonly HashSet<string> _rememberedAllowAlways = new(StringComparer.Ordinal);

    /// <summary>Creates the policy.</summary>
    /// <param name="options">Rules and defaults from configuration.</param>
    /// <param name="autoApprove"><c>--auto-approve</c>: turn every Ask into Allow.</param>
    public ApprovalPolicy(ApprovalOptions options, bool autoApprove)
    {
        _options = options;
        _autoApprove = autoApprove;
    }

    /// <summary>Decides for one call.</summary>
    public ApprovalDecision Decide(string toolName, ToolRisk risk, ToolArguments arguments)
    {
        ApprovalDecision decision = FindMatchingRule(toolName, arguments)
            ?? GetDefaultForRisk(risk);

        if (decision == ApprovalDecision.Ask
            && (_autoApprove || _rememberedAllowAlways.Contains(toolName)))
        {
            decision = ApprovalDecision.Allow;
        }

        return decision;
    }

    /// <summary>The user answered "always allow" for <paramref name="toolName"/>: stop asking for it in this run.</summary>
    public void RememberAllowAlways(string toolName)
    {
        _rememberedAllowAlways.Add(toolName);
    }

    private ApprovalDecision? FindMatchingRule(string toolName, ToolArguments arguments)
    {
        foreach (ApprovalRule rule in _options.Rules)
        {
            if (!string.Equals(rule.Tool, toolName, StringComparison.Ordinal))
            {
                continue;
            }

            if (!string.IsNullOrEmpty(rule.ArgumentContains))
            {
                string canonicalJson = arguments.ToCanonicalJson();
                if (!canonicalJson.Contains(rule.ArgumentContains, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            return rule.Decision;
        }

        return null;
    }

    private ApprovalDecision GetDefaultForRisk(ToolRisk risk) => risk switch
    {
        ToolRisk.ReadOnly => ApprovalDecision.Allow,
        ToolRisk.Write => _options.DefaultForWrite,
        ToolRisk.Execute => _options.DefaultForExecute,
        ToolRisk.External => _options.DefaultForExternal,
        _ => ApprovalDecision.Ask
    };
}
