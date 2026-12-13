using System.Text.Json.Nodes;

namespace AgentDemo.Core.Tools.Builtin;

/// <summary>Tool wrapper around <see cref="ArithmeticEvaluator"/>: exact arithmetic instead of mental maths.</summary>
public sealed class CalculatorTool : IAgentTool
{
    /// <inheritdoc />
    public string Name => "calculator";

    /// <inheritdoc />
    public string Description =>
        "Evaluates an arithmetic expression exactly. Supports + - * / % ^ and parentheses, for example 2*(3+4)/7.";

    /// <inheritdoc />
    public JsonObject ParametersSchema { get; } = JsonNode.Parse("""
        {"type":"object","properties":{
          "expression":{"type":"string","description":"the arithmetic expression"}},
         "required":["expression"]}
        """)!.AsObject();

    /// <inheritdoc />
    public ToolRisk Risk => ToolRisk.ReadOnly;

    /// <inheritdoc />
    public Task<ToolResult> InvokeAsync(ToolArguments arguments, ToolContext context, CancellationToken cancellationToken)
    {
        var expression = arguments.GetRequiredString("expression");
        if (!ArithmeticEvaluator.TryEvaluate(expression, out var value, out var error))
        {
            return Task.FromResult(ToolResult.Fail(ToolErrorKind.InvalidArguments, error));
        }

        return Task.FromResult(ToolResult.Ok(FormatResult(value)));
    }

    /// <summary>
    /// The value in invariant culture without trailing zeros after the decimal point: <c>20</c> stays <c>"20"</c>, <c>2.50</c>
    /// becomes <c>"2.5"</c>, <c>3.0</c> becomes <c>"3"</c>.
    /// </summary>
    public static string FormatResult(decimal value)
    {
        var text = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!text.Contains('.'))
        {
            return text;
        }

        return text.TrimEnd('0').TrimEnd('.');
    }
}
