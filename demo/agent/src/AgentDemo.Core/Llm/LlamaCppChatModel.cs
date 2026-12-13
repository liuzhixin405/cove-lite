using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;

namespace AgentDemo.Core.Llm;

/// <summary>
/// Chat model for an OpenAI-compatible server such as llama.cpp's <c>llama-server</c>.
/// Supports native tool calls, JSON mode, separate reasoning text and token usage.
/// </summary>
public sealed class LlamaCppChatModel : IChatModel
{
    private const int ErrorBodyPreviewLength = 200;

    /// <summary>Keeps '+', '<' and non-ASCII text readable instead of escaping them as \uXXXX.</summary>
    private static readonly JsonSerializerOptions ReadableJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly HttpClient _httpClient;
    private readonly ModelProfileOptions _profile;
    private readonly string _chatUrl;
    private readonly string _serverRoot;

    /// <summary>Creates a model for <paramref name="profile"/> that sends requests through <paramref name="httpClient"/>.</summary>
    public LlamaCppChatModel(HttpClient httpClient, ModelProfileOptions profile)
    {
        _httpClient = httpClient;
        _profile = profile;

        var baseUrl = profile.BaseUrl.TrimEnd('/');
        _chatUrl = baseUrl + "/chat/completions";
        _serverRoot = baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseUrl[..^3] : baseUrl;
    }

    /// <inheritdoc />
    public string Name => _profile.Name;

    /// <inheritdoc />
    public async Task<ChatResponse> CompleteAsync(ChatRequest request, CancellationToken cancellationToken)
    {
        var body = BuildRequestBody(request);
        var stopwatch = Stopwatch.StartNew();

        var responseText = await SendAsync(HttpMethod.Post, _chatUrl, body.ToJsonString(ReadableJson), cancellationToken);

        return ParseResponse(responseText, stopwatch.Elapsed);
    }

    /// <summary>
    /// Reads the context window (<c>n_ctx</c>) from <c>/props</c>, or from <c>/v1/models</c> when that fails.
    /// Returns <c>null</c> when the server does not report it.
    /// </summary>
    public async Task<int?> GetContextWindowTokensAsync(CancellationToken cancellationToken)
    {
        var fromProps = await TryReadNumberAsync(
            _serverRoot + "/props", root => root["default_generation_settings"]?["n_ctx"], cancellationToken);
        if (fromProps != null)
        {
            return fromProps;
        }

        return await TryReadNumberAsync(
            _profile.BaseUrl.TrimEnd('/') + "/models", root => root["data"]?[0]?["meta"]?["n_ctx"], cancellationToken);
    }

    /// <summary>Checks that the server answers, without generating anything.</summary>
    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken)
    {
        try
        {
            await SendAsync(HttpMethod.Get, _profile.BaseUrl.TrimEnd('/') + "/models", null, cancellationToken);
            return true;
        }
        catch (ModelCallException)
        {
            return false;
        }
    }

    private JsonObject BuildRequestBody(ChatRequest request)
    {
        var messages = new JsonArray();
        foreach (var message in request.Messages)
        {
            messages.Add(ToWireMessage(message));
        }

        var body = new JsonObject
        {
            ["model"] = _profile.Model,
            ["messages"] = messages,
            ["temperature"] = request.Temperature ?? _profile.Temperature,
            ["max_tokens"] = request.MaxTokens ?? _profile.MaxTokens,
            ["stream"] = false
        };

        if (request.Tools.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var tool in request.Tools)
            {
                tools.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = tool.ParametersSchema.DeepClone()
                    }
                });
            }

            body["tools"] = tools;
        }

        if (request.JsonMode)
        {
            body["response_format"] = new JsonObject { ["type"] = "json_object" };
        }

        if (_profile.DisableThinking)
        {
            body["chat_template_kwargs"] = new JsonObject { ["enable_thinking"] = false };
        }

        return body;
    }

    private static JsonObject ToWireMessage(ChatMessage message)
    {
        var wire = new JsonObject
        {
            ["role"] = message.Role.ToString().ToLowerInvariant(),
            ["content"] = message.Content
        };

        if (message.ToolCalls.Count > 0)
        {
            var calls = new JsonArray();
            foreach (var call in message.ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = call.ArgumentsJson }
                });
            }

            wire["tool_calls"] = calls;
        }

        if (message.ToolCallId != null)
        {
            wire["tool_call_id"] = message.ToolCallId;
        }

        return wire;
    }

    private ChatResponse ParseResponse(string responseText, TimeSpan latency)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(responseText);
        }
        catch (JsonException exception)
        {
            throw new ModelCallException($"模型返回的不是 JSON：{Preview(responseText)}", innerException: exception);
        }

        try
        {
            return ReadResponse(root, responseText, latency);
        }
        catch (Exception exception) when (exception is InvalidOperationException or FormatException or ArgumentOutOfRangeException)
        {
            // A field of another type than the API's (a number where text belongs, an object instead of the choices array), or an
            // empty choices array.
            throw new ModelCallException($"模型返回的字段类型不对：{Preview(responseText)}", innerException: exception);
        }
    }

    private ChatResponse ReadResponse(JsonNode? root, string responseText, TimeSpan latency)
    {
        var choice = root?["choices"]?[0];
        var message = choice?["message"];
        if (choice == null || message == null)
        {
            throw new ModelCallException($"模型返回里没有 choices[0].message：{Preview(responseText)}");
        }

        var toolCalls = new List<ToolCall>();
        if (message["tool_calls"] is JsonArray wireCalls)
        {
            foreach (var wireCall in wireCalls)
            {
                var function = wireCall?["function"];
                var arguments = function?["arguments"];
                toolCalls.Add(new ToolCall(
                    wireCall?["id"]?.GetValue<string>() ?? $"call_{toolCalls.Count + 1}",
                    function?["name"]?.GetValue<string>() ?? "",
                    arguments is JsonValue value && value.TryGetValue<string>(out var text)
                        ? text
                        : arguments?.ToJsonString(ReadableJson) ?? "{}"));
            }
        }

        return new ChatResponse
        {
            Content = message["content"]?.GetValue<string>() ?? "",
            ReasoningContent = message["reasoning_content"]?.GetValue<string>(),
            ToolCalls = toolCalls,
            FinishReason = choice["finish_reason"]?.GetValue<string>() ?? "stop",
            Usage = new TokenUsage(
                root?["usage"]?["prompt_tokens"]?.GetValue<int>() ?? 0,
                root?["usage"]?["completion_tokens"]?.GetValue<int>() ?? 0),
            Latency = latency,
            ModelName = Name
        };
    }

    private async Task<int?> TryReadNumberAsync(string url, Func<JsonNode, JsonNode?> select, CancellationToken cancellationToken)
    {
        try
        {
            var text = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
            var node = select(JsonNode.Parse(text)!);
            return node?.GetValue<int>();
        }
        catch (Exception exception) when (exception is ModelCallException or JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>Sends one request and returns the body text; maps every failure to <see cref="ModelCallException"/>.</summary>
    private async Task<string> SendAsync(HttpMethod method, string url, string? jsonBody, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_profile.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var httpRequest = new HttpRequestMessage(method, url);

        if (!string.IsNullOrEmpty(_profile.ApiKey))
        {
            httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _profile.ApiKey);
        }

        if (jsonBody != null)
        {
            httpRequest.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _httpClient.SendAsync(httpRequest, linked.Token);
            var responseText = await response.Content.ReadAsStringAsync(linked.Token);

            if (!response.IsSuccessStatusCode)
            {
                throw new ModelCallException(
                    $"HTTP {(int)response.StatusCode}：{Preview(responseText)}", statusCode: (int)response.StatusCode);
            }

            return responseText;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ModelCallException(
                $"模型调用超时（{_profile.TimeoutSeconds} 秒）", isTimeout: true, innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new ModelCallException(
                $"无法连接模型服务：{exception.Message}", isConnectionFailure: true, innerException: exception);
        }
    }

    private static string Preview(string text) =>
        text.Length <= ErrorBodyPreviewLength ? text : text[..ErrorBodyPreviewLength];
}
