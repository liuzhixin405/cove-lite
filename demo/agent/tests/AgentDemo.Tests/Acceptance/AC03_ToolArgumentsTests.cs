using System.Text.Json.Nodes;
using AgentDemo.Core.Tools;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-03")]
[Trait("Card", "L-03")]
public class AC03_ToolArgumentsTests
{
    private static readonly JsonObject ReadFileSchema = JsonNode.Parse("""
        {
          "type": "object",
          "properties": {
            "path": { "type": "string", "description": "file path" },
            "start_line": { "type": "integer" },
            "recursive": { "type": "boolean" },
            "mode": { "type": "string", "enum": ["a", "b"] },
            "tags": { "type": "array", "items": { "type": "string" } }
          },
          "required": ["path"]
        }
        """)!.AsObject();

    [Fact]
    public void Parse_EmptyString_MeansNoArguments()
    {
        Assert.Empty(ToolArguments.Parse("").Raw);
        Assert.Empty(ToolArguments.Parse("  ").Raw);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("\"text\"")]
    [InlineData("not json")]
    public void Parse_NotAJsonObject_ThrowsToolArgumentException(string json)
    {
        Assert.Throws<ToolArgumentException>(() => ToolArguments.Parse(json));
    }

    [Fact]
    public void Validate_ValidArguments_ReturnsNoErrors()
    {
        var arguments = ToolArguments.Parse("""{"path":"a.txt","start_line":2,"mode":"a","tags":["x","y"]}""");

        Assert.Empty(arguments.Validate(ReadFileSchema));
        Assert.Equal(2, arguments.GetOptionalInt("start_line"));
    }

    [Fact]
    public void Validate_MissingRequired_NamesTheParameter()
    {
        var errors = ToolArguments.Parse("{}").Validate(ReadFileSchema);

        Assert.Equal(["缺少必填参数 'path'"], errors);
    }

    [Fact]
    public void Validate_WrongType_ReportsExpectedAndActualType()
    {
        var errors = ToolArguments.Parse("""{"path":3}""").Validate(ReadFileSchema);

        Assert.Equal(["参数 'path' 应为 string，实际为 number"], errors);
    }

    [Fact]
    public void Validate_FractionForInteger_IsRejected()
    {
        var errors = ToolArguments.Parse("""{"path":"a","start_line":1.5}""").Validate(ReadFileSchema);

        Assert.Equal(["参数 'start_line' 应为 integer，实际为 number"], errors);
    }

    [Fact]
    public void Validate_ValueOutsideEnum_ListsAllowedValues()
    {
        var errors = ToolArguments.Parse("""{"path":"a","mode":"x"}""").Validate(ReadFileSchema);

        Assert.Equal(["参数 'mode' 的值 'x' 不在允许值 [a, b] 中"], errors);
    }

    [Fact]
    public void Validate_ArrayItemOfWrongType_IsReported()
    {
        var errors = ToolArguments.Parse("""{"path":"a","tags":["x",5]}""").Validate(ReadFileSchema);

        Assert.Single(errors);
        Assert.Contains("tags", errors[0]);
        Assert.Contains("string", errors[0]);
    }

    [Fact]
    public void Validate_SeveralProblems_ReportsAllOfThem()
    {
        var errors = ToolArguments.Parse("""{"start_line":"x"}""").Validate(ReadFileSchema);

        Assert.Equal(2, errors.Count);
    }

    [Fact]
    public void Validate_UnknownExtraArgument_IsAllowed()
    {
        Assert.Empty(ToolArguments.Parse("""{"path":"a","extra":1}""").Validate(ReadFileSchema));
    }

    [Fact]
    public void GetRequiredString_Missing_ThrowsToolArgumentException()
    {
        var arguments = ToolArguments.Parse("{}");

        var exception = Assert.Throws<ToolArgumentException>(() => arguments.GetRequiredString("path"));
        Assert.Contains("path", exception.Message);
    }

    [Fact]
    public void Getters_ReturnTypedValuesOrNull()
    {
        var arguments = ToolArguments.Parse("""{"path":"a.txt","n":3,"flag":true,"list":["x","y"]}""");

        Assert.Equal("a.txt", arguments.GetRequiredString("path"));
        Assert.Equal("a.txt", arguments.GetOptionalString("path"));
        Assert.Null(arguments.GetOptionalString("missing"));
        Assert.Equal(3, arguments.GetOptionalInt("n"));
        Assert.Null(arguments.GetOptionalInt("missing"));
        Assert.True(arguments.GetOptionalBool("flag"));
        Assert.Null(arguments.GetOptionalBool("missing"));
        Assert.Equal(["x", "y"], arguments.GetStringList("list"));
        Assert.Empty(arguments.GetStringList("missing"));
    }

    [Fact]
    public void ToCanonicalJson_SortsKeysRecursivelyWithoutWhitespace()
    {
        var arguments = ToolArguments.Parse("""{ "b": 1, "a": { "d": 2, "c": [3, {"z":1,"y":2}] } }""");

        Assert.Equal("""{"a":{"c":[3,{"y":2,"z":1}],"d":2},"b":1}""", arguments.ToCanonicalJson());
    }

    [Fact]
    public void ToCanonicalJson_SameArgumentsInDifferentOrder_AreEqual()
    {
        var first = ToolArguments.Parse("""{"path":"a","line":1}""").ToCanonicalJson();
        var second = ToolArguments.Parse("""{"line":1,"path":"a"}""").ToCanonicalJson();

        Assert.Equal(first, second);
    }

    [Fact]
    public void Validate_RequiredParameterIsNull_ReportsTypeNull()
    {
        var errors = ToolArguments.Parse("""{"path":null}""").Validate(ReadFileSchema);

        Assert.Equal(["参数 'path' 应为 string，实际为 null"], errors);
    }

    [Fact]
    public void Validate_OptionalParameterIsNull_ReportsTypeNull()
    {
        var errors = ToolArguments.Parse("""{"path":"a.txt","start_line":null}""").Validate(ReadFileSchema);

        Assert.Equal(["参数 'start_line' 应为 integer，实际为 null"], errors);
    }

    [Fact]
    public void OptionalGetters_JsonNull_ReturnNull()
    {
        var arguments = ToolArguments.Parse("""{"s":null,"n":null,"b":null}""");

        Assert.Null(arguments.GetOptionalString("s"));
        Assert.Null(arguments.GetOptionalInt("n"));
        Assert.Null(arguments.GetOptionalBool("b"));
    }

    [Theory]
    [InlineData("""{"n":1.5}""", "integer")]
    [InlineData("""{"n":3000000000}""", "integer")]
    [InlineData("""{"n":"3"}""", "integer")]
    public void GetOptionalInt_WrongType_ThrowsWithNameAndExpectedType(string json, string expectedType)
    {
        var exception = Assert.Throws<ToolArgumentException>(() => ToolArguments.Parse(json).GetOptionalInt("n"));

        Assert.Contains("'n'", exception.Message);
        Assert.Contains(expectedType, exception.Message);
    }

    [Fact]
    public void OptionalGetters_WrongType_ThrowWithNameAndExpectedType()
    {
        var arguments = ToolArguments.Parse("""{"s":1,"b":"yes"}""");

        var stringError = Assert.Throws<ToolArgumentException>(() => arguments.GetOptionalString("s"));
        var boolError = Assert.Throws<ToolArgumentException>(() => arguments.GetOptionalBool("b"));

        Assert.Contains("'s'", stringError.Message);
        Assert.Contains("string", stringError.Message);
        Assert.Contains("'b'", boolError.Message);
        Assert.Contains("boolean", boolError.Message);
    }

    [Fact]
    public void GetOptionalInt_WholeNumberWrittenWithFraction_IsAccepted()
    {
        Assert.Equal(2, ToolArguments.Parse("""{"n":2.0}""").GetOptionalInt("n"));
    }
}
