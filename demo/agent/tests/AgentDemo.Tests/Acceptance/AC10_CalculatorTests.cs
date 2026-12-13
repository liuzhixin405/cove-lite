using AgentDemo.Core.Tools;
using AgentDemo.Core.Tools.Builtin;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-10")]
[Trait("Card", "L-08")]
public class AC10_CalculatorTests
{
    [Theory]
    [InlineData("2*(3+4)/7", "2")]
    [InlineData("2^10", "1024")]
    [InlineData("-3 + 2", "-1")]
    [InlineData("10 % 4", "2")]
    [InlineData("0.1 + 0.2", "0.3")]
    [InlineData("2^3^2", "512")]
    [InlineData("-2^2", "4")]
    [InlineData("1.50 + 1.50", "3")]
    [InlineData("1.5 * 1", "1.5")]
    [InlineData("  ( 1 + 2 ) * 3 ", "9")]
    [InlineData("7 / 2", "3.5")]
    [InlineData("2^0", "1")]
    [InlineData("--5", "5")]
    public void TryEvaluate_ValidExpression_ReturnsExactValue(string expression, string expected)
    {
        Assert.True(ArithmeticEvaluator.TryEvaluate(expression, out var value, out var error), error);
        Assert.Equal("", error);
        Assert.Equal(expected, value.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TryEvaluate_DivisionByZero_FailsWithMessage()
    {
        Assert.False(ArithmeticEvaluator.TryEvaluate("1/0", out _, out var error));
        Assert.Contains("除数为零", error);
        Assert.False(ArithmeticEvaluator.TryEvaluate("5 % 0", out _, out error));
        Assert.Contains("除数为零", error);
    }

    [Fact]
    public void TryEvaluate_IncompleteExpression_FailsWithPosition()
    {
        Assert.False(ArithmeticEvaluator.TryEvaluate("2 +", out _, out var error));
        Assert.Contains("位置", error);
    }

    [Theory]
    [InlineData("System.IO.File")]
    [InlineData("2 + abc")]
    [InlineData("(1 + 2")]
    [InlineData("1 + 2)")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryEvaluate_InvalidInput_Fails(string? expression)
    {
        Assert.False(ArithmeticEvaluator.TryEvaluate(expression, out _, out var error));
        Assert.NotEqual("", error);
    }

    [Fact]
    public void TryEvaluate_TooLongExpression_Fails()
    {
        var expression = string.Join("+", Enumerable.Repeat("1", 150));

        Assert.True(expression.Length > ArithmeticEvaluator.MaxExpressionLength);
        Assert.False(ArithmeticEvaluator.TryEvaluate(expression, out _, out var error));
        Assert.Contains("200", error);
    }

    [Theory]
    [InlineData("2^65")]
    [InlineData("2^-1")]
    [InlineData("2^1.5")]
    public void TryEvaluate_ExponentOutsideZeroToSixtyFourInteger_Fails(string expression)
    {
        Assert.False(ArithmeticEvaluator.TryEvaluate(expression, out _, out var error));
        Assert.NotEqual("", error);
    }

    [Fact]
    public void TryEvaluate_Overflow_FailsWithMessage()
    {
        Assert.False(ArithmeticEvaluator.TryEvaluate("10^64 * 10^64", out _, out var error));
        Assert.Contains("溢出", error);
    }

    [Fact]
    public async Task CalculatorTool_Success_ReturnsTheNumber()
    {
        using var workspace = new TempWorkspace();

        var result = await TestToolContext.InvokeAsync(new CalculatorTool(), workspace, """{"expression":"6*7"}""");

        Assert.True(result.Success, result.Error);
        Assert.Equal("42", result.Output);
    }

    [Fact]
    public async Task CalculatorTool_Failure_IsInvalidArgumentsWithReason()
    {
        using var workspace = new TempWorkspace();

        var result = await TestToolContext.InvokeAsync(new CalculatorTool(), workspace, """{"expression":"1/0"}""");

        Assert.False(result.Success);
        Assert.Equal(ToolErrorKind.InvalidArguments, result.ErrorKind);
        Assert.Contains("除数为零", result.Error);
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData(".")]
    [InlineData("٣+1")]
    [InlineData("2 3")]
    [InlineData("*2")]
    [InlineData("()")]
    public void TryEvaluate_MalformedNumbers_FailWithoutThrowing(string expression)
    {
        Assert.False(ArithmeticEvaluator.TryEvaluate(expression, out var value, out var error));
        Assert.Equal(0m, value);
        Assert.NotEqual("", error);
    }

    [Fact]
    public void TryEvaluate_DeeplyNestedParentheses_AreEvaluated()
    {
        var expression = new string('(', 90) + "1" + new string(')', 90);

        Assert.True(ArithmeticEvaluator.TryEvaluate(expression, out var value, out var error), error);
        Assert.Equal(1m, value);
    }

    [Theory]
    [InlineData("10*2", "20")]
    [InlineData("100", "100")]
    [InlineData("0", "0")]
    [InlineData("5/2", "2.5")]
    [InlineData("0.10*10", "1")]
    [InlineData("1.50+0", "1.5")]
    public void TheResult_KeepsTheZerosOfWholeNumbers_AndDropsTrailingDecimalZeros(string expression, string expected)
    {
        Assert.True(ArithmeticEvaluator.TryEvaluate(expression, out var value, out var error), error);

        Assert.Equal(expected, CalculatorTool.FormatResult(value));
    }
}
