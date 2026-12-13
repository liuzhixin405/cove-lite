using System.Text.Json.Nodes;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Runtime;
using AgentDemo.Core.Tools;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-02")]
[Trait("Card", "L-12")]
public class AC02_JsonActionProtocolTests
{
    private static Func<string> Ids()
    {
        var next = 0;
        return () => $"call_{++next}";
    }

    private static ParsedAction Parse(string text) => JsonActionProtocol.Parse(text, Ids());

    private static ToolCall SingleCall(ParsedAction parsed)
    {
        Assert.Null(parsed.ParseError);
        Assert.Null(parsed.FinalAnswer);
        return Assert.Single(parsed.ToolCalls);
    }

    private static JsonObject Arguments(ToolCall call) => JsonNode.Parse(call.ArgumentsJson)!.AsObject();

    [Fact]
    public void Parse_OldReadInsideFenceWithText_IsReadFile()
    {
        var call = SingleCall(Parse("好的\n```json\n{\"action\":\"read\",\"path\":\"a.txt\"}\n```"));

        Assert.Equal("call_1", call.Id);
        Assert.Equal("read_file", call.Name);
        Assert.Equal("a.txt", Arguments(call)["path"]!.GetValue<string>());
        Assert.Null(Arguments(call)["action"]);
    }

    [Fact]
    public void Parse_OldReadStart_IsRenamedToStartLine()
    {
        var call = SingleCall(Parse("""{"action":"read","path":"a.txt","start":3,"line_count":2}"""));

        Assert.Equal(3, Arguments(call)["start_line"]!.GetValue<int>());
        Assert.Equal(2, Arguments(call)["line_count"]!.GetValue<int>());
        Assert.Null(Arguments(call)["start"]);
    }

    [Theory]
    [InlineData("write", "write_file")]
    [InlineData("search", "search_files")]
    [InlineData("note", "note")]
    public void Parse_OldActionNames_MapToNewToolNames(string action, string tool)
    {
        var call = SingleCall(Parse($$"""{"action":"{{action}}","content":"x"}"""));

        Assert.Equal(tool, call.Name);
        Assert.Equal("x", Arguments(call)["content"]!.GetValue<string>());
    }

    [Fact]
    public void Parse_OldEditWithSearchReplace_IsReplaceTextWithRenamedArguments()
    {
        var call = SingleCall(Parse("""{"action":"edit","path":"a.cs","search":"foo","replace":"bar"}"""));

        Assert.Equal("replace_text", call.Name);
        Assert.Equal("""{"path":"a.cs","old":"foo","new":"bar"}""", call.ArgumentsJson);
    }

    [Fact]
    public void Parse_OldEditWithLineNumbers_IsEditLines()
    {
        var call = SingleCall(Parse("""{"action":"edit","path":"a.cs","start":2,"end":3,"content":"x"}"""));

        Assert.Equal("edit_lines", call.Name);
        Assert.Equal("""{"path":"a.cs","start":2,"end":3,"content":"x"}""", call.ArgumentsJson);
    }

    [Fact]
    public void Parse_NewFormat_UsesToolAndArguments()
    {
        var call = SingleCall(Parse("""{"tool":"list_dir","arguments":{"path":"src","max_entries":5}}"""));

        Assert.Equal("list_dir", call.Name);
        Assert.Equal("""{"path":"src","max_entries":5}""", call.ArgumentsJson);
    }

    [Fact]
    public void Parse_NewFormatWithoutArguments_HasEmptyObject()
    {
        Assert.Equal("{}", SingleCall(Parse("""{"tool":"list_dir"}""")).ArgumentsJson);
    }

    [Fact]
    public void Parse_NonAsciiArguments_AreNotEscaped()
    {
        var call = SingleCall(Parse("""{"tool":"note","arguments":{"content":"你好 1+1"}}"""));

        Assert.Equal("""{"content":"你好 1+1"}""", call.ArgumentsJson);
    }

    [Fact]
    public void Parse_Array_IsSeveralCallsInOrderWithFreshIds()
    {
        var parsed = Parse("""[{"tool":"read_file","arguments":{"path":"a"}},{"action":"read","path":"b"}]""");

        Assert.Null(parsed.ParseError);
        Assert.Equal(["call_1", "call_2"], parsed.ToolCalls.Select(call => call.Id).ToList());
        Assert.Equal(["a", "b"], parsed.ToolCalls.Select(call => Arguments(call)["path"]!.GetValue<string>()).ToList());
    }

    [Fact]
    public void Parse_Done_IsFinalAnswer()
    {
        var parsed = Parse("""{"action":"done","summary":"完成"}""");

        Assert.Equal("完成", parsed.FinalAnswer);
        Assert.Empty(parsed.ToolCalls);
        Assert.Null(parsed.ParseError);
    }

    [Fact]
    public void Parse_FinalAnswerField_IsFinalAnswer()
    {
        Assert.Equal("答案", Parse("""{"final_answer":"答案"}""").FinalAnswer);
    }

    [Fact]
    public void Parse_Thought_IsKeptAndNotPassedAsArgument()
    {
        var parsed = Parse("""{"thought":"先看文件","action":"read","path":"a.txt"}""");

        Assert.Equal("先看文件", parsed.Thought);
        Assert.Null(Arguments(parsed.ToolCalls[0])["thought"]);
    }

    [Fact]
    public void Parse_ThoughtWithNewFormat_IsKept()
    {
        Assert.Equal("想一想", Parse("""{"thought":"想一想","tool":"list_dir","arguments":{}}""").Thought);
    }

    [Theory]
    [InlineData("""{"action":""")]
    [InlineData("没有 JSON")]
    [InlineData("""{"action":"fly"}""")]
    [InlineData("""{"foo":1}""")]
    [InlineData("""[{"tool":"read_file"},{"final_answer":"x"}]""")]
    [InlineData("""{"tool":"read_file","arguments":"a.txt"}""")]
    [InlineData("42")]
    public void Parse_InvalidReply_HasParseErrorWithExampleAndNoCalls(string text)
    {
        var parsed = Parse(text);

        Assert.NotNull(parsed.ParseError);
        Assert.StartsWith("解析失败：", parsed.ParseError);
        Assert.EndsWith("。请只输出一个 JSON 对象，例如 " + JsonActionProtocol.FormatExample, parsed.ParseError);
        Assert.Empty(parsed.ToolCalls);
        Assert.Null(parsed.FinalAnswer);
    }

    [Fact]
    public void Parse_UnknownAction_ErrorNamesTheAction()
    {
        Assert.Contains("fly", Parse("""{"action":"fly"}""").ParseError);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("```json\n[ ]\n```")]
    public void Parse_EmptyArray_IsAParseErrorNotAFinalAnswer(string text)
    {
        var parsed = Parse(text);

        Assert.Equal("解析失败：数组为空。请只输出一个 JSON 对象，例如 " + JsonActionProtocol.FormatExample, parsed.ParseError);
        Assert.Empty(parsed.ToolCalls);
        Assert.Null(parsed.FinalAnswer);
    }

    [Fact]
    public void FormatObservation_Success_ShowsToolAndOutput()
    {
        Assert.Equal("观察：[read_file] hello", JsonActionProtocol.FormatObservation("read_file", ToolResult.Ok("hello")));
    }

    [Fact]
    public void FormatObservation_Failure_ShowsErrorKind()
    {
        var observation = JsonActionProtocol.FormatObservation("read_file", ToolResult.Fail(ToolErrorKind.NotFound, "没有 a.txt"));

        Assert.Equal("观察：[read_file] ERROR(NotFound): 没有 a.txt", observation);
    }

    [Theory]
    [InlineData("""{"action":5}""")]
    [InlineData("""{"tool":5}""")]
    [InlineData("""{"tool":["a"]}""")]
    [InlineData("""{"final_answer":5}""")]
    [InlineData("""{"final_answer":null}""")]
    [InlineData("""{"action":"read","path":"a.txt","thought":5}""")]
    [InlineData("""{"action":"done","summary":5}""")]
    [InlineData("""{"tool":"read_file","thought":{"x":1}}""")]
    [InlineData("""[{"tool":"read_file","thought":{"x":1}}]""")]
    [InlineData("""[{"action":7}]""")]
    public void Parse_ValueOfWrongJsonType_IsParseErrorAndNeverThrows(string text)
    {
        var parsed = Parse(text);

        Assert.NotNull(parsed.ParseError);
        Assert.StartsWith("解析失败：", parsed.ParseError);
        Assert.Empty(parsed.ToolCalls);
        Assert.Null(parsed.FinalAnswer);
    }

    [Fact]
    public void Parse_DoneWithoutSummary_IsEmptyFinalAnswer()
    {
        var parsed = Parse("""{"action":"done"}""");

        Assert.Equal("", parsed.FinalAnswer);
        Assert.Null(parsed.ParseError);
    }
}
