using AgentDemo.Core.Parser;
using Xunit;

namespace AgentDemo.Tests;

public class ActionParserTests
{
    [Fact]
    public void Parse_ValidJson_ReturnsAction()
    {
        var json = "{\"action\":\"read\",\"path\":\"test.txt\",\"start\":1,\"line_count\":10}";
        var action = ActionParser.Parse(json);

        Assert.Equal("read", action.Type);
        Assert.Equal("test.txt", action.Path);
        Assert.Equal(1, action.StartLine);
        Assert.Equal(10, action.LineCount);
    }

    [Fact]
    public void Parse_WriteAction_ParsesContent()
    {
        var json = "{\"action\":\"write\",\"path\":\"out.txt\",\"content\":\"hello world\"}";
        var action = ActionParser.Parse(json);

        Assert.Equal("write", action.Type);
        Assert.Equal("out.txt", action.Path);
        Assert.Equal("hello world", action.Content);
    }

    [Fact]
    public void Parse_EditAction_SetsReplaceMode()
    {
        var json = "{\"action\":\"edit\",\"path\":\"f.cs\",\"content\":\"new\",\"start\":2,\"end\":5}";
        var action = ActionParser.Parse(json);

        Assert.Equal("edit", action.Type);
        Assert.Equal("replace", action.Parameters["mode"].ToString());
        Assert.Equal(2, action.Parameters["start"]);
        Assert.Equal(5, action.Parameters["end"]);
    }

    [Fact]
    public void Parse_EditAction_SetsInsertMode()
    {
        var json = "{\"action\":\"edit\",\"path\":\"f.cs\",\"content\":\"new line\",\"after\":3}";
        var action = ActionParser.Parse(json);

        Assert.Equal("edit", action.Type);
        Assert.Equal("insert", action.Parameters["mode"].ToString());
        Assert.Equal(3, action.Parameters["after"]);
    }

    [Fact]
    public void Parse_InvalidJson_ThrowsFormatException()
    {
        Assert.Throws<FormatException>(() => ActionParser.Parse("not json"));
    }

    [Fact]
    public void Parse_EmptyString_ThrowsArgumentException()
    {
        Assert.Throws<ArgumentException>(() => ActionParser.Parse(""));
    }

    [Fact]
    public void TryParse_InvalidJson_ReturnsFalse()
    {
        var result = ActionParser.TryParse("{bad}", out var action, out var error);

        Assert.False(result);
        Assert.Null(action);
        Assert.NotNull(error);
    }

    [Fact]
    public void TryParse_ValidJson_ReturnsTrue()
    {
        var result = ActionParser.TryParse("{\"action\":\"done\"}", out var action, out var error);

        Assert.True(result);
        Assert.NotNull(action);
        Assert.Equal("done", action!.Type);
        Assert.Null(error);
    }

    [Fact]
    public void Parse_SearchAction_ParsesPattern()
    {
        var json = "{\"action\":\"search\",\"pattern\":\"TODO\",\"path\":\"src\"}";
        var action = ActionParser.Parse(json);

        Assert.Equal("search", action.Type);
        Assert.Equal("TODO", action.Pattern);
        Assert.Equal("src", action.Path);
    }

    [Fact]
    public void Parse_TypeFieldAsAlternative_ParsesCorrectly()
    {
        var json = "{\"type\":\"note\",\"content\":\"a note\"}";
        var action = ActionParser.Parse(json);

        Assert.Equal("note", action.Type);
        Assert.Equal("a note", action.Content);
    }
}
