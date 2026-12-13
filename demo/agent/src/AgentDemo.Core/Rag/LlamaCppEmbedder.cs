using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;

namespace AgentDemo.Core.Rag;

/// <summary>
/// Embeddings from an OpenAI-compatible server (<c>POST &lt;BaseUrl&gt;/embeddings</c>), for example llama.cpp started with
/// <c>--embedding</c>. A server that does not support it answers with an error status (such as 501), which becomes a
/// <see cref="Llm.ModelCallException"/> that carries the status code.
/// </summary>
public sealed class LlamaCppEmbedder : IEmbedder
{
    private const int ErrorBodyPreviewLength = 200;

    private readonly HttpClient _httpClient;
    private readonly ModelProfileOptions _profile;
    private readonly string _embeddingsUrl;

    /// <summary>Creates the embedder for <paramref name="profile"/>.</summary>
    public LlamaCppEmbedder(HttpClient httpClient, ModelProfileOptions profile)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(profile);
        _httpClient = httpClient;
        _profile = profile;
        _embeddingsUrl = profile.BaseUrl.TrimEnd('/') + "/embeddings";
    }

    /// <inheritdoc />
    public async Task<float[]> EmbedAsync(string text, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(text);

        var body = new JsonObject { ["model"] = _profile.Model, ["input"] = text };
        var responseText = await SendAsync(body.ToJsonString(), cancellationToken);
        return ParseEmbedding(responseText);
    }

    private async Task<string> SendAsync(string jsonBody, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_profile.TimeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var request = new HttpRequestMessage(HttpMethod.Post, _embeddingsUrl)
        {
            Content = new StringContent(jsonBody, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(_profile.ApiKey))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _profile.ApiKey);
        }

        try
        {
            using var response = await _httpClient.SendAsync(request, linked.Token);
            var responseText = await response.Content.ReadAsStringAsync(linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                var preview = responseText.Length <= ErrorBodyPreviewLength ? responseText : responseText[..ErrorBodyPreviewLength] + "…";
                throw new Llm.ModelCallException($"HTTP {(int)response.StatusCode}：{preview}", statusCode: (int)response.StatusCode);
            }

            return responseText;
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new Llm.ModelCallException($"嵌入调用超时（{_profile.TimeoutSeconds} 秒）", isTimeout: true, innerException: exception);
        }
        catch (HttpRequestException exception)
        {
            throw new Llm.ModelCallException($"无法连接嵌入服务：{exception.Message}", isConnectionFailure: true, innerException: exception);
        }
    }

    private static float[] ParseEmbedding(string responseText)
    {
        try
        {
            var firstItem = JsonNode.Parse(responseText)?["data"]?.AsArray().FirstOrDefault();
            var vector = firstItem?["embedding"]?.AsArray()
                ?? throw new InvalidDataException("回复里没有 data[0].embedding");
            var result = vector.Select(item => item!.GetValue<float>()).ToArray();
            return result.Length > 0 ? result : throw new InvalidDataException("嵌入向量为空");
        }
        catch (Exception exception) when (exception is JsonException or InvalidDataException or InvalidOperationException or FormatException)
        {
            throw new Llm.ModelCallException($"嵌入回复无法解析：{exception.Message}", innerException: exception);
        }
    }
}
