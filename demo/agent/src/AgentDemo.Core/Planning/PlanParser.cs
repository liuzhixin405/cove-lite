using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Planning;

/// <summary>Reads a plan from the model's JSON (chapter 6).</summary>
public static class PlanParser
{
    /// <summary>Largest number of steps a plan may have.</summary>
    public const int MaxSteps = 20;

    /// <summary>Reads a whole plan; see the other overload for the format and the errors.</summary>
    public static bool TryParse(JsonNode? json, string goal, [NotNullWhen(true)] out Plan? plan, out string error) =>
        TryParse(json, goal, [], out plan, out error);

    /// <summary>
    /// Reads <c>{"goal":"…","steps":[{"id":"1","description":"…","depends_on":["…"],"acceptance":["…"]}]}</c>.
    /// The plan's goal is <paramref name="goal"/> (the model's restatement is ignored). <paramref name="completedStepIds"/>
    /// are steps finished earlier (when replanning): new steps may depend on them but must not reuse their ids.
    /// On failure <paramref name="plan"/> is <c>null</c> and <paramref name="error"/> says why; on success the error is empty.
    /// </summary>
    public static bool TryParse(
        JsonNode? json,
        string goal,
        IReadOnlyCollection<string> completedStepIds,
        [NotNullWhen(true)] out Plan? plan,
        out string error)
    {
        ArgumentNullException.ThrowIfNull(goal);
        ArgumentNullException.ThrowIfNull(completedStepIds);
        plan = null;
        error = "";
        if (json is not JsonObject planObject || planObject["steps"] is not JsonArray stepsArray)
        {
            error = "计划 JSON 缺少 steps 数组";
            return false;
        }
        if (stepsArray.Count == 0)
        {
            error = "计划没有步骤";
            return false;
        }
        if (stepsArray.Count > MaxSteps)
        {
            error = $"步骤数超过 {MaxSteps}";
            return false;
        }
        var completed = completedStepIds.ToHashSet();
        var parsed = new List<PlanStep>();
        var seenIds = new HashSet<string>();
        for (int index = 0; index < stepsArray.Count; index++)
        {
            if (!ReadStep(stepsArray[index], index + 1, seenIds, completed, out var step, out error))
            {
                return false;
            }
            parsed.Add(step!);
        }
        if (!CheckDependenciesExist(parsed, completed, out error))
        {
            return false;
        }
        var cycle = FindCycles(parsed, completed);
        if (cycle != null)
        {
            error = $"计划有循环依赖：{string.Join(", ", cycle)}";
            return false;
        }
        plan = new Plan(goal, parsed);
        return true;
    }

    private static bool ReadStep(JsonNode? node, int stepNumber, HashSet<string> seenIds, HashSet<string> completed, out PlanStep? step, out string error)
    {
        step = null;
        if (node is not JsonObject stepObject || !TryReadId(stepObject["id"], out var id) || !TryReadDescription(stepObject["description"], out var description))
        {
            error = $"第 {stepNumber} 个步骤缺少 id 或 description";
            return false;
        }
        if (!seenIds.Add(id))
        {
            error = $"步骤 id 重复：{id}";
            return false;
        }
        if (completed.Contains(id))
        {
            error = $"步骤 id 与已完成的步骤重复：{id}";
            return false;
        }
        if (!TryReadDependsOn(stepObject["depends_on"], id, out var dependsOn, out error))
        {
            return false;
        }
        if (!TryReadAcceptance(stepObject["acceptance"], id, out var acceptance, out error))
        {
            return false;
        }
        step = new PlanStep { Id = id, Description = description, DependsOn = dependsOn, AcceptanceCriteria = acceptance };
        return true;
    }

    private static bool TryReadId(JsonNode? node, out string id)
    {
        id = "";
        if (node is JsonValue jsonValue)
        {
            if (jsonValue.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
            {
                id = text.Trim();
                return true;
            }
            if (jsonValue.TryGetValue<long>(out var number))
            {
                id = number.ToString(CultureInfo.InvariantCulture);
                return true;
            }
        }
        return false;
    }

    private static bool TryReadDescription(JsonNode? node, out string description)
    {
        description = "";
        if (node is JsonValue jsonValue && jsonValue.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text))
        {
            description = text.Trim();
            return true;
        }
        return false;
    }

    private static bool TryReadDependsOn(JsonNode? node, string stepId, out IReadOnlyList<string> dependsOn, out string error)
    {
        dependsOn = [];
        error = "";
        // 缺省或 JSON null 表示没有
        if (node == null)
        {
            return true;
        }
        if (node is not JsonArray array)
        {
            error = $"步骤 {stepId} 的 depends_on 格式错误";
            return false;
        }
        var list = new List<string>();
        foreach (var item in array)
        {
            if (!TryReadId(item, out var dependencyId))
            {
                error = $"步骤 {stepId} 的 depends_on 格式错误";
                return false;
            }
            list.Add(dependencyId);
        }
        dependsOn = list;
        return true;
    }

    private static bool TryReadAcceptance(JsonNode? node, string stepId, out IReadOnlyList<string> acceptance, out string error)
    {
        acceptance = [];
        error = "";
        // 缺省或 JSON null 表示没有
        if (node == null)
        {
            return true;
        }
        if (node is not JsonArray array)
        {
            error = $"步骤 {stepId} 的 acceptance 格式错误";
            return false;
        }
        var list = new List<string>();
        foreach (var item in array)
        {
            if (item is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var text))
            {
                error = $"步骤 {stepId} 的 acceptance 格式错误";
                return false;
            }
            var trimmed = text.Trim();
            if (trimmed.Length > 0)
            {
                list.Add(trimmed);
            }
        }
        acceptance = list;
        return true;
    }

    private static bool CheckDependenciesExist(List<PlanStep> steps, HashSet<string> completed, out string error)
    {
        var stepIds = steps.Select(step => step.Id).ToHashSet();
        foreach (var step in steps)
        {
            foreach (var dependency in step.DependsOn)
            {
                if (!stepIds.Contains(dependency) && !completed.Contains(dependency))
                {
                    error = $"步骤 {step.Id} 依赖了不存在的步骤 {dependency}";
                    return false;
                }
            }
        }
        error = "";
        return true;
    }

    /// <summary>拓扑排序：反复取走依赖全部已完成的步骤，剩下的就是循环依赖里的步骤。</summary>
    private static List<string>? FindCycles(List<PlanStep> steps, HashSet<string> completed)
    {
        var resolved = new HashSet<string>(completed);
        var remaining = steps.Select(step => step.Id).ToHashSet();
        bool changed = true;
        while (changed)
        {
            changed = false;
            foreach (var step in steps)
            {
                if (remaining.Contains(step.Id) && step.DependsOn.All(dependencyId => resolved.Contains(dependencyId)))
                {
                    resolved.Add(step.Id);
                    remaining.Remove(step.Id);
                    changed = true;
                }
            }
        }
        if (remaining.Count == 0)
        {
            return null;
        }
        return steps.Where(step => remaining.Contains(step.Id)).Select(step => step.Id).ToList();
    }
}
