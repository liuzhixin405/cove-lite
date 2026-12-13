using System.Net;
using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-09")]
[Trait("Card", "C-03")]
public class AC09_LlamaCppChatModelTests
{
    private static ModelProfileOptions Profile(int timeoutSeconds = 5, string? apiKey = null) => new()
    {
        Name = "strong",
        BaseUrl = "http://llm.test:8080/v1",
        Model = "qwen",
        MaxTokens = 123,
        Temperature = 0.3,
        TimeoutSeconds = timeoutSeconds,
        ApiKey = apiKey
    };

    private static LlamaCppChatModel Model(StubHttpMessageHandler handler, ModelProfileOptions? profile = null) =>
        new(new HttpClient(handler), profile ?? Profile());

    private const string TextReply = """
        {"model":"qwen","choices":[{"finish_reason":"stop","message":{"role":"assistant","content":"hello"}}],
         "usage":{"prompt_tokens":12,"completion_tokens":3,"total_tokens":15}}
        """;

    [Fact]
    public async Task Complete_PlainText_MapsContentUsageAndFinishReason()
    {
        var handler = StubHttpMessageHandler.Returning(TextReply);

        var response = await Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("hi")] }, CancellationToken.None);

        Assert.Equal("hello", response.Content);
        Assert.Equal("stop", response.FinishReason);
        Assert.Equal(new TokenUsage(12, 3), response.Usage);
        Assert.Equal("strong", response.ModelName);
        Assert.Empty(response.ToolCalls);
        Assert.Null(response.ReasoningContent);
        Assert.Equal("POST http://llm.test:8080/v1/chat/completions", handler.RequestLines[0]);
    }

    [Fact]
    public async Task Complete_RequestBody_UsesProfileDefaultsAndRoles()
    {
        var handler = StubHttpMessageHandler.Returning(TextReply);
        var call = new ToolCall("c1", "read_file", """{"path":"a.txt"}""");
        var request = new ChatRequest
        {
            Messages =
            [
                ChatMessage.System("sys"),
                ChatMessage.User("hi"),
                ChatMessage.Assistant("", [call]),
                ChatMessage.ToolResult("c1", "file text")
            ]
        };

        await Model(handler).CompleteAsync(request, CancellationToken.None);

        var body = JsonNode.Parse(handler.RequestBodies[0]!)!;
        Assert.Equal("qwen", body["model"]!.GetValue<string>());
        Assert.Equal(123, body["max_tokens"]!.GetValue<int>());
        Assert.Equal(0.3, body["temperature"]!.GetValue<double>(), 3);
        Assert.False(body["stream"]!.GetValue<bool>());
        var messages = body["messages"]!.AsArray();
        Assert.Equal(["system", "user", "assistant", "tool"], messages.Select(m => m!["role"]!.GetValue<string>()));
        var wireCall = messages[2]!["tool_calls"]![0]!;
        Assert.Equal("c1", wireCall["id"]!.GetValue<string>());
        Assert.Equal("function", wireCall["type"]!.GetValue<string>());
        Assert.Equal("read_file", wireCall["function"]!["name"]!.GetValue<string>());
        Assert.Equal("""{"path":"a.txt"}""", wireCall["function"]!["arguments"]!.GetValue<string>());
        Assert.Equal("c1", messages[3]!["tool_call_id"]!.GetValue<string>());
        Assert.Null(body["tools"]);
        Assert.Null(body["response_format"]);
        Assert.Null(body["chat_template_kwargs"]);
    }

    [Fact]
    public async Task Complete_AProfileWithDisableThinking_AsksTheServerNotToThink()
    {
        var handler = StubHttpMessageHandler.Returning(TextReply);
        var profile = Profile();
        profile.DisableThinking = true;

        await Model(handler, profile).CompleteAsync(new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None);

        var body = JsonNode.Parse(handler.RequestBodies[0]!)!;
        Assert.False(body["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Complete_RequestOverrides_WinOverProfileDefaults()
    {
        var handler = StubHttpMessageHandler.Returning(TextReply);

        await Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")], Temperature = 0, MaxTokens = 50, JsonMode = true },
            CancellationToken.None);

        var body = JsonNode.Parse(handler.RequestBodies[0]!)!;
        Assert.Equal(0, body["temperature"]!.GetValue<double>());
        Assert.Equal(50, body["max_tokens"]!.GetValue<int>());
        Assert.Equal("json_object", body["response_format"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Complete_WithTools_SendsFunctionDefinitions()
    {
        var handler = StubHttpMessageHandler.Returning(TextReply);
        var schema = JsonNode.Parse("""{"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}""")!.AsObject();

        await Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")], Tools = [new ToolSpec("read_file", "Reads", schema)] },
            CancellationToken.None);

        var tool = JsonNode.Parse(handler.RequestBodies[0]!)!["tools"]![0]!;
        Assert.Equal("function", tool["type"]!.GetValue<string>());
        Assert.Equal("read_file", tool["function"]!["name"]!.GetValue<string>());
        Assert.Equal("Reads", tool["function"]!["description"]!.GetValue<string>());
        Assert.Equal("object", tool["function"]!["parameters"]!["type"]!.GetValue<string>());
    }

    [Fact]
    public async Task Complete_ToolCallsAndReasoning_AreMapped()
    {
        const string reply = """
            {"choices":[{"finish_reason":"tool_calls","message":{"role":"assistant","content":null,
              "reasoning_content":"thinking...",
              "tool_calls":[
                {"id":"call_9","type":"function","function":{"name":"read_file","arguments":"{\"path\":\"a.txt\"}"}},
                {"id":"call_10","type":"function","function":{"name":"calculator","arguments":{"expression":"1+1"}}}]}}],
             "usage":{"prompt_tokens":5,"completion_tokens":7}}
            """;

        var response = await Model(StubHttpMessageHandler.Returning(reply)).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None);

        Assert.Equal("tool_calls", response.FinishReason);
        Assert.Equal("", response.Content);
        Assert.Equal("thinking...", response.ReasoningContent);
        Assert.Equal(2, response.ToolCalls.Count);
        Assert.Equal(new ToolCall("call_9", "read_file", """{"path":"a.txt"}"""), response.ToolCalls[0]);
        Assert.Equal("calculator", response.ToolCalls[1].Name);
        Assert.Equal("""{"expression":"1+1"}""", response.ToolCalls[1].ArgumentsJson);
    }

    [Fact]
    public async Task Complete_ApiKey_IsSentAsBearerToken()
    {
        var handler = StubHttpMessageHandler.Returning(TextReply);

        await Model(handler, Profile(apiKey: "secret")).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None);

        Assert.Equal("Bearer secret", handler.AuthorizationHeaders[0]);
    }

    [Fact]
    public async Task Complete_Http503_ThrowsWithStatusCode()
    {
        var handler = StubHttpMessageHandler.Returning("busy", HttpStatusCode.ServiceUnavailable);

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None));

        Assert.Equal(503, exception.StatusCode);
        Assert.False(exception.IsTimeout);
        Assert.False(exception.IsConnectionFailure);
    }

    [Fact]
    public async Task Complete_ServerNotReachable_IsConnectionFailure()
    {
        var handler = new StubHttpMessageHandler((_, _, _) => throw new HttpRequestException("refused"));

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None));

        Assert.True(exception.IsConnectionFailure);
    }

    [Fact]
    public async Task Complete_NoAnswerWithinTimeout_IsTimeout()
    {
        var handler = new StubHttpMessageHandler(async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return StubHttpMessageHandler.Json("{}");
        });
        var model = Model(handler, Profile(timeoutSeconds: 1));

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => model.CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None));

        Assert.True(exception.IsTimeout);
    }

    [Fact]
    public async Task Complete_CallerCancels_ThrowsOperationCanceledNotModelCallException()
    {
        var handler = new StubHttpMessageHandler(async (_, _, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return StubHttpMessageHandler.Json("{}");
        });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, cancellation.Token));
    }

    [Fact]
    public async Task Complete_BodyIsNotJson_ThrowsWithFirst200Characters()
    {
        var handler = StubHttpMessageHandler.Returning(new string('x', 500));

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Model(handler).CompleteAsync(
            new ChatRequest { Messages = [ChatMessage.User("x")] }, CancellationToken.None));

        Assert.Contains(new string('x', 200), exception.Message);
        Assert.DoesNotContain(new string('x', 201), exception.Message);
    }

    [Fact]
    public async Task GetContextWindowTokens_ReadsPropsFirst()
    {
        var handler = StubHttpMessageHandler.Returning("""{"default_generation_settings":{"n_ctx":65536}}""");

        Assert.Equal(65536, await Model(handler).GetContextWindowTokensAsync(CancellationToken.None));
        Assert.Equal("GET http://llm.test:8080/props", handler.RequestLines[0]);
    }

    [Fact]
    public async Task GetContextWindowTokens_PropsMissing_FallsBackToModelsMeta()
    {
        var handler = new StubHttpMessageHandler((request, _, _) => Task.FromResult(
            request.RequestUri!.AbsolutePath == "/props"
                ? StubHttpMessageHandler.Json("nope", HttpStatusCode.NotFound)
                : StubHttpMessageHandler.Json("""{"data":[{"meta":{"n_ctx":32768}}]}""")));

        Assert.Equal(32768, await Model(handler).GetContextWindowTokensAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetContextWindowTokens_BothFail_ReturnsNull()
    {
        var handler = StubHttpMessageHandler.Returning("nope", HttpStatusCode.NotFound);

        Assert.Null(await Model(handler).GetContextWindowTokensAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IsAvailable_DoesNotGenerateAnything()
    {
        var handler = StubHttpMessageHandler.Returning("""{"data":[]}""");

        Assert.True(await Model(handler).IsAvailableAsync(CancellationToken.None));
        Assert.DoesNotContain(handler.RequestLines, line => line.Contains("chat/completions"));
    }

    [Fact]
    public async Task IsAvailable_ServerDown_ReturnsFalse()
    {
        var handler = new StubHttpMessageHandler((_, _, _) => throw new HttpRequestException("refused"));

        Assert.False(await Model(handler).IsAvailableAsync(CancellationToken.None));
    }
}
