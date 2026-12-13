using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools;

/// <summary>Raised when tool arguments are not a JSON object.</summary>
public sealed class ToolArgumentException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ToolArgumentException(string message) : base(message)
    {
    }
}

/// <summary>Parsed arguments of a tool call, with validation against a parameter schema.</summary>
public sealed class ToolArguments
{
    private ToolArguments(JsonObject raw)
    {
        Raw = raw;
    }

    /// <summary>The arguments object.</summary>
    public JsonObject Raw { get; }

    /// <summary>
    /// Parses a JSON object string. An empty string means no arguments.
    /// </summary>
    /// <exception cref="ToolArgumentException">The text is not a JSON object.</exception>
    public static ToolArguments Parse(string argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return new ToolArguments(new JsonObject());
        }

        JsonNode? node;
        try
        {
            node = JsonNode.Parse(argumentsJson);
        }
        catch (JsonException exception)
        {
            throw new ToolArgumentException($"不是有效的 JSON: {exception.Message}");
        }

        if (node is not JsonObject jsonObject)
        {
            throw new ToolArgumentException("参数必须是 JSON 对象");
        }

        return new ToolArguments(jsonObject);
    }

    /// <summary>
    /// Checks the arguments against <paramref name="parametersSchema"/> (type, properties, required, enum, items).
    /// Returns the error messages; an empty list means valid.
    /// </summary>
    public IReadOnlyList<string> Validate(JsonObject parametersSchema)
    {
        var errors = new List<string>();
        if (parametersSchema.TryGetPropertyValue("required", out var requiredNode) && requiredNode is JsonArray requiredNames)
        {
            foreach (var requiredEntry in requiredNames)
            {
                if (requiredEntry is JsonValue requiredValue && requiredValue.GetValueKind() == JsonValueKind.String)
                {
                    var name = requiredValue.GetValue<string>();
                    if (!Raw.ContainsKey(name))
                    {
                        errors.Add($"缺少必填参数 '{name}'");
                    }
                }
            }
        }

        if (parametersSchema.TryGetPropertyValue("properties", out var propertiesNode) && propertiesNode is JsonObject properties)
        {
            foreach (var (name, schemaNode) in properties)
            {
                if (!Raw.TryGetPropertyValue(name, out var value))
                {
                    continue;
                }

                if (schemaNode is not JsonObject schema)
                {
                    continue;
                }

                var expectedType = schema.TryGetPropertyValue("type", out var typeNode) && typeNode is JsonValue typeValue
                    ? typeValue.GetValue<string>() : null;
                if (expectedType is not null && !CheckType(name, value, expectedType, out var typeError))
                {
                    errors.Add(typeError!);
                }

                if (schema.TryGetPropertyValue("enum", out var enumNode) && enumNode is JsonArray allowedValues)
                {
                    var allowed = allowedValues.Select(allowedValue => allowedValue?.GetValue<string>() ?? "").ToList();
                    var stringValue = value is JsonValue valueNode && valueNode.GetValueKind() == JsonValueKind.String ? valueNode.GetValue<string>() : null;
                    if (stringValue is not null && !allowed.Contains(stringValue))
                    {
                        errors.Add($"参数 '{name}' 的值 '{stringValue}' 不在允许值 [{string.Join(", ", allowed)}] 中");
                    }
                }

                if (expectedType == "array" && value is JsonArray items && schema.TryGetPropertyValue("items", out var itemsNode)
                    && itemsNode is JsonObject itemsSchema && itemsSchema.TryGetPropertyValue("type", out var itemTypeNode) && itemTypeNode is JsonValue itemTypeValue)
                {
                    var itemType = itemTypeValue.GetValue<string>();
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (!CheckType($"{name}[{i}]", items[i], itemType, out var itemError))
                        {
                            errors.Add(itemError!);
                        }
                    }
                }
            }
        }

        return errors;
    }

    private static bool CheckType(string name, JsonNode? node, string expectedType, out string? error)
    {
        error = null;
        var actual = GetJsonTypeName(node);
        bool ok = expectedType switch
        {
            "string" => actual == "string",
            "integer" => actual == "number" && node is JsonValue numberValue && numberValue.GetValueKind() == JsonValueKind.Number && numberValue.GetValue<double>() == Math.Floor(numberValue.GetValue<double>()),
            "number" => actual == "number",
            "boolean" => actual == "boolean",
            "array" => actual == "array",
            "object" => actual == "object",
            _ => true
        };
        if (!ok)
        {
            error = $"参数 '{name}' 应为 {expectedType}，实际为 {actual}";
        }
        return ok;
    }

    private static string GetJsonTypeName(JsonNode? node)
    {
        if (node is JsonObject)
        {
            return "object";
        }
        if (node is JsonArray)
        {
            return "array";
        }
        if (node is JsonValue value)
        {
            var kind = value.GetValueKind();
            return kind switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True => "boolean",
                JsonValueKind.False => "boolean",
                JsonValueKind.Null => "null",
                _ => "null"
            };
        }
        return "null";
    }

    /// <summary>Returns the string argument <paramref name="name"/>; throws <see cref="ToolArgumentException"/> when missing.</summary>
    public string GetRequiredString(string name)
    {
        if (!Raw.TryGetPropertyValue(name, out var node) || node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            throw new ToolArgumentException($"缺少必填参数 '{name}' 或类型不是 string");
        }
        return value.GetValue<string>();
    }

    private bool TryGetPresentValue(string name, out JsonNode node)
    {
        if (Raw.TryGetPropertyValue(name, out var value) && value is not null)
        {
            node = value;
            return true;
        }
        node = null!;
        return false;
    }

    /// <summary>Returns the string argument, or <c>null</c> when it is missing or JSON null.</summary>
    /// <exception cref="ToolArgumentException">The value is present but not a string.</exception>
    public string? GetOptionalString(string name)
    {
        if (!TryGetPresentValue(name, out var node))
        {
            return null;
        }
        if (node is not JsonValue value || value.GetValueKind() != JsonValueKind.String)
        {
            throw new ToolArgumentException($"参数 '{name}' 应为 string");
        }
        return value.GetValue<string>();
    }

    /// <summary>Returns the integer argument, or <c>null</c> when it is missing or JSON null. <c>2.0</c> counts as 2.</summary>
    /// <exception cref="ToolArgumentException">The value is present but not a whole number within the range of <see cref="int"/>.</exception>
    public int? GetOptionalInt(string name)
    {
        if (!TryGetPresentValue(name, out var node))
        {
            return null;
        }
        if (node is not JsonValue value || !value.TryGetValue<decimal>(out var numberValue)
            || numberValue != decimal.Truncate(numberValue)
            || numberValue < int.MinValue || numberValue > int.MaxValue)
        {
            throw new ToolArgumentException($"参数 '{name}' 应为 integer");
        }
        return (int)numberValue;
    }

    /// <summary>Returns the boolean argument, or <c>null</c> when it is missing or JSON null.</summary>
    /// <exception cref="ToolArgumentException">The value is present but not <c>true</c> or <c>false</c>.</exception>
    public bool? GetOptionalBool(string name)
    {
        if (!TryGetPresentValue(name, out var node))
        {
            return null;
        }
        if (node is JsonValue value && value.GetValueKind() == JsonValueKind.True)
        {
            return true;
        }
        if (node is JsonValue falseValue && falseValue.GetValueKind() == JsonValueKind.False)
        {
            return false;
        }
        throw new ToolArgumentException($"参数 '{name}' 应为 boolean");
    }

    /// <summary>Returns a string array argument; an empty list when it is missing.</summary>
    public IReadOnlyList<string> GetStringList(string name)
    {
        if (!Raw.TryGetPropertyValue(name, out var node) || node is not JsonArray items)
        {
            return Array.Empty<string>();
        }
        var list = new List<string>();
        foreach (var item in items)
        {
            if (item is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                list.Add(value.GetValue<string>());
            }
        }
        return list;
    }

    /// <summary>
    /// JSON with object keys sorted alphabetically (recursively) and no whitespace.
    /// Used to compare calls for the watchdog and the failed-call ledger.
    /// </summary>
    public string ToCanonicalJson() =>
        SortNode(Raw)?.ToJsonString(new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            WriteIndented = false
        }) ?? "{}";

    private static JsonNode? SortNode(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject jsonObject:
            {
                var sorted = new JsonObject();
                foreach (var key in jsonObject.Select(property => property.Key).OrderBy(name => name, StringComparer.Ordinal))
                {
                    sorted[key] = SortNode(jsonObject[key]);
                }
                return sorted;
            }
            case JsonArray items:
            {
                var sorted = new JsonArray();
                foreach (var item in items)
                {
                    sorted.Add(SortNode(item));
                }
                return sorted;
            }
            default:
                return node?.DeepClone();
        }
    }
}
