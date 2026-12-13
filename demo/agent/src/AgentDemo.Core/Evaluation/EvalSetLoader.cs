using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Runtime;

namespace AgentDemo.Core.Evaluation;

/// <summary>Reads evaluation sets from JSON (chapter 19, test files and evaluation sets).</summary>
public static class EvalSetLoader
{
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>Reads the file (UTF-8) and parses it; the source name in messages is the file path. A missing file throws <see cref="FileNotFoundException"/>.</summary>
    public static EvalSet Load(string path)
    {
        // Checked here so that a missing directory also gives FileNotFoundException, as documented
        // (File.ReadAllText would throw DirectoryNotFoundException for it).
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"评估集文件不存在：{path}", path);
        }

        return Parse(File.ReadAllText(path), path);
    }

    /// <summary>
    /// Parses the JSON text. The property names are camelCase and read ignoring case; unknown properties are ignored; comments and
    /// trailing commas are allowed. Required: <c>name</c> (non-blank string), <c>cases</c> (an array, may be empty), and in every case
    /// <c>id</c> and <c>task</c> (non-blank strings). Optional with defaults: <c>workspaceFiles</c> (object of strings),
    /// <c>script</c> (array), <c>expectedTrajectory</c> (array of <c>{"name","arguments"?}</c>, <c>name</c> required),
    /// <c>trajectoryMode</c> (<c>exact</c>, <c>inOrder</c> or <c>anyOrder</c>, any case; default <c>inOrder</c>), <c>mustContain</c> (array of strings),
    /// <c>referenceAnswer</c>, <c>minSimilarity</c> (number from 0 to 1), <c>useJudge</c> (boolean), <c>expectedStatus</c> (a <see cref="RunStatus"/>
    /// name such as <c>completed</c> or <c>blocked</c>, any case; default <c>completed</c>).
    /// Any problem throws <see cref="InvalidDataException"/> whose message is
    /// <c>&lt;sourceName&gt;：第 &lt;n&gt; 个用例（&lt;id&gt;）的 &lt;field&gt; &lt;problem&gt;</c> (n counts from 1; <c>&lt;id&gt;</c> and its parentheses are left out when the id itself is
    /// the problem) for a case, and <c>&lt;sourceName&gt;：&lt;field&gt; &lt;problem&gt;</c> for the top level; invalid JSON says <c>不是有效的 JSON</c>.
    /// A repeated id reports the second case: <c>… 的 id 重复</c>.
    /// </summary>
    public static EvalSet Parse(string json, string sourceName)
    {
        JsonObject root = ParseRoot(json, sourceName);
        string name = ReadRequiredTopLevelString(root, "name", sourceName);
        JsonArray caseNodes = ReadRequiredTopLevelArray(root, "cases", sourceName);

        List<EvalCase> cases = [];
        HashSet<string> seenIds = new(StringComparer.Ordinal);
        for (int index = 0; index < caseNodes.Count; index++)
        {
            int caseNumber = index + 1;
            cases.Add(ParseCase(caseNodes[index], sourceName, caseNumber, seenIds));
        }

        return new EvalSet(name, cases);
    }

    /// <summary>
    /// The cases whose ids are in <paramref name="caseIds"/>, in the order of the set. <c>null</c> or an empty list gives all cases. An id that is not in
    /// the set throws <see cref="ArgumentException"/> whose message contains the unknown id and then the available ids separated by <c>、</c>.
    /// </summary>
    public static IReadOnlyList<EvalCase> Filter(EvalSet set, IReadOnlyList<string>? caseIds)
    {
        if (caseIds is null || caseIds.Count == 0)
        {
            return set.Cases;
        }

        HashSet<string> availableIds = set.Cases.Select(evalCase => evalCase.Id).ToHashSet(StringComparer.Ordinal);
        foreach (string caseId in caseIds)
        {
            if (!availableIds.Contains(caseId))
            {
                string availableList = string.Join("、", set.Cases.Select(evalCase => evalCase.Id));
                throw new ArgumentException($"没有这个用例：{caseId}。可用的用例：{availableList}");
            }
        }

        HashSet<string> wantedIds = caseIds.ToHashSet(StringComparer.Ordinal);
        return set.Cases.Where(evalCase => wantedIds.Contains(evalCase.Id)).ToList();
    }

    private static JsonObject ParseRoot(string json, string sourceName)
    {
        JsonNode? rootNode;
        try
        {
            rootNode = JsonNode.Parse(json, documentOptions: DocumentOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException($"{sourceName}：不是有效的 JSON（{exception.Message}）");
        }

        if (rootNode is not JsonObject rootObject)
        {
            throw new InvalidDataException($"{sourceName}：不是 JSON 对象");
        }

        return rootObject;
    }

    /// <summary>The value of the property whose name equals <paramref name="propertyName"/> ignoring case; JSON <c>null</c> and a missing property both give <c>null</c>.</summary>
    private static JsonNode? FindProperty(JsonObject jsonObject, string propertyName)
    {
        foreach (KeyValuePair<string, JsonNode?> property in jsonObject)
        {
            if (string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static bool TryReadString(JsonNode? node, out string text)
    {
        if (node is JsonValue value && value.TryGetValue(out string? stringValue))
        {
            text = stringValue;
            return true;
        }

        text = string.Empty;
        return false;
    }

    private static string ReadRequiredTopLevelString(JsonObject root, string field, string sourceName)
    {
        if (!TryReadString(FindProperty(root, field), out string text) || string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidDataException($"{sourceName}：{field} 缺失或不是非空字符串");
        }

        return text;
    }

    private static JsonArray ReadRequiredTopLevelArray(JsonObject root, string field, string sourceName)
    {
        if (FindProperty(root, field) is not JsonArray array)
        {
            throw new InvalidDataException($"{sourceName}：{field} 缺失或不是数组");
        }

        return array;
    }

    private static EvalCase ParseCase(JsonNode? caseNode, string sourceName, int caseNumber, HashSet<string> seenIds)
    {
        if (caseNode is not JsonObject caseObject)
        {
            throw new InvalidDataException($"{sourceName}：第 {caseNumber} 个用例不是对象");
        }

        if (!TryReadString(FindProperty(caseObject, "id"), out string id) || string.IsNullOrWhiteSpace(id))
        {
            throw new InvalidDataException($"{sourceName}：第 {caseNumber} 个用例的 id 缺失或不是非空字符串");
        }

        // From here on every message names the case: "<source>：第 n 个用例（id）的 <field> <problem>".
        string messagePrefix = $"{sourceName}：第 {caseNumber} 个用例（{id}）的 ";
        if (!seenIds.Add(id))
        {
            throw new InvalidDataException($"{messagePrefix}id 重复");
        }

        if (!TryReadString(FindProperty(caseObject, "task"), out string task) || string.IsNullOrWhiteSpace(task))
        {
            throw new InvalidDataException($"{messagePrefix}task 缺失或不是非空字符串");
        }

        return new EvalCase
        {
            Id = id,
            Task = task,
            WorkspaceFiles = ReadWorkspaceFiles(caseObject, messagePrefix),
            Script = ReadScript(caseObject, messagePrefix),
            ExpectedTrajectory = ReadExpectedTrajectory(caseObject, messagePrefix),
            TrajectoryMode = ReadTrajectoryMode(caseObject, messagePrefix),
            MustContain = ReadMustContain(caseObject, messagePrefix),
            ReferenceAnswer = ReadReferenceAnswer(caseObject, messagePrefix),
            MinSimilarity = ReadMinSimilarity(caseObject, messagePrefix),
            UseJudge = ReadUseJudge(caseObject, messagePrefix),
            ExpectedStatus = ReadExpectedStatus(caseObject, messagePrefix)
        };
    }

    private static IReadOnlyDictionary<string, string> ReadWorkspaceFiles(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "workspaceFiles");
        if (node is null)
        {
            return new Dictionary<string, string>();
        }

        if (node is not JsonObject filesObject)
        {
            throw new InvalidDataException($"{messagePrefix}workspaceFiles 应为对象，值为字符串");
        }

        Dictionary<string, string> files = [];
        foreach (KeyValuePair<string, JsonNode?> file in filesObject)
        {
            if (!TryReadString(file.Value, out string content))
            {
                throw new InvalidDataException($"{messagePrefix}workspaceFiles 值应为字符串");
            }

            files[file.Key] = content;
        }

        return files;
    }

    private static JsonArray? ReadScript(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "script");
        if (node is null)
        {
            return null;
        }

        if (node is not JsonArray scriptArray)
        {
            throw new InvalidDataException($"{messagePrefix}script 应为数组");
        }

        return (JsonArray)scriptArray.DeepClone();
    }

    private static IReadOnlyList<ExpectedToolCall> ReadExpectedTrajectory(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "expectedTrajectory");
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray trajectoryArray)
        {
            throw new InvalidDataException($"{messagePrefix}expectedTrajectory 应为数组");
        }

        List<ExpectedToolCall> expectedCalls = [];
        foreach (JsonNode? callNode in trajectoryArray)
        {
            if (callNode is not JsonObject callObject)
            {
                throw new InvalidDataException($"{messagePrefix}expectedTrajectory 每项应为对象");
            }

            if (!TryReadString(FindProperty(callObject, "name"), out string toolName) || string.IsNullOrWhiteSpace(toolName))
            {
                throw new InvalidDataException($"{messagePrefix}expectedTrajectory 每项的 name 应为非空字符串");
            }

            JsonNode? argumentsNode = FindProperty(callObject, "arguments");
            JsonObject? arguments = null;
            if (argumentsNode is not null)
            {
                if (argumentsNode is not JsonObject argumentsObject)
                {
                    throw new InvalidDataException($"{messagePrefix}expectedTrajectory 每项的 arguments 应为对象");
                }

                // Detached copy, like the script, so the case does not keep the whole parsed document alive.
                arguments = (JsonObject)argumentsObject.DeepClone();
            }

            expectedCalls.Add(new ExpectedToolCall(toolName, arguments));
        }

        return expectedCalls;
    }

    private static TrajectoryMode ReadTrajectoryMode(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "trajectoryMode");
        if (node is null)
        {
            return TrajectoryMode.InOrder;
        }

        if (!TryReadString(node, out string modeText))
        {
            throw new InvalidDataException($"{messagePrefix}trajectoryMode 应为字符串");
        }

        // Match the member names only. Enum.TryParse would also accept numbers ("1", "-1") and
        // comma-separated combinations ("exact, inOrder"), which are not valid modes.
        foreach (TrajectoryMode mode in Enum.GetValues<TrajectoryMode>())
        {
            if (string.Equals(mode.ToString(), modeText, StringComparison.OrdinalIgnoreCase))
            {
                return mode;
            }
        }

        throw new InvalidDataException($"{messagePrefix}trajectoryMode 应为 exact、inOrder 或 anyOrder");
    }

    private static IReadOnlyList<string> ReadMustContain(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "mustContain");
        if (node is null)
        {
            return [];
        }

        if (node is not JsonArray mustContainArray)
        {
            throw new InvalidDataException($"{messagePrefix}mustContain 应为字符串数组");
        }

        List<string> requiredTexts = [];
        foreach (JsonNode? itemNode in mustContainArray)
        {
            if (!TryReadString(itemNode, out string requiredText))
            {
                throw new InvalidDataException($"{messagePrefix}mustContain 每项应为字符串");
            }

            requiredTexts.Add(requiredText);
        }

        return requiredTexts;
    }

    private static string? ReadReferenceAnswer(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "referenceAnswer");
        if (node is null)
        {
            return null;
        }

        if (!TryReadString(node, out string referenceAnswer))
        {
            throw new InvalidDataException($"{messagePrefix}referenceAnswer 应为字符串");
        }

        return referenceAnswer;
    }

    private static double? ReadMinSimilarity(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "minSimilarity");
        if (node is null)
        {
            return null;
        }

        if (node is not JsonValue value || !value.TryGetValue(out double minSimilarity) || minSimilarity < 0 || minSimilarity > 1)
        {
            throw new InvalidDataException($"{messagePrefix}minSimilarity 应为 0 到 1 的数字");
        }

        return minSimilarity;
    }

    private static bool ReadUseJudge(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "useJudge");
        if (node is null)
        {
            return false;
        }

        if (node is not JsonValue value || !value.TryGetValue(out bool useJudge))
        {
            throw new InvalidDataException($"{messagePrefix}useJudge 应为布尔值");
        }

        return useJudge;
    }

    private static RunStatus ReadExpectedStatus(JsonObject caseObject, string messagePrefix)
    {
        JsonNode? node = FindProperty(caseObject, "expectedStatus");
        if (node is null)
        {
            return RunStatus.Completed;
        }

        if (TryReadString(node, out string statusText))
        {
            // Names only, for the same reason as in ReadTrajectoryMode.
            foreach (RunStatus status in Enum.GetValues<RunStatus>())
            {
                if (string.Equals(status.ToString(), statusText, StringComparison.OrdinalIgnoreCase))
                {
                    return status;
                }
            }
        }

        string allowedNames = string.Join("、", Enum.GetNames<RunStatus>().Select(name => char.ToLowerInvariant(name[0]) + name[1..]));
        throw new InvalidDataException($"{messagePrefix}expectedStatus 应为 {allowedNames} 之一");
    }
}
