using System.Net;
using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Core.Rag;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-22")]
[Trait("Card", "C-12")]
public class AC22_LlamaCppEmbedderTests
{
    private static ModelProfileOptions Profile(int timeoutSeconds = 5, string? apiKey = null) => new()
    {
        Name = "strong",
        BaseUrl = "http://llm.test:8080/v1/",
        Model = "embed-model",
        TimeoutSeconds = timeoutSeconds,
        ApiKey = apiKey
    };

    private static LlamaCppEmbedder Embedder(StubHttpMessageHandler handler, ModelProfileOptions? profile = null) =>
        new(new HttpClient(handler), profile ?? Profile());

    [Fact]
    public async Task Embed_PostsTheTextAndModel_AndReadsTheFirstEmbedding()
    {
        var handler = StubHttpMessageHandler.Returning("""{"data":[{"embedding":[0.5,-1,2.25],"index":0}]}""");

        var vector = await Embedder(handler).EmbedAsync("退款政策", CancellationToken.None);

        Assert.Equal(new[] { 0.5f, -1f, 2.25f }, vector);
        Assert.Equal("POST http://llm.test:8080/v1/embeddings", Assert.Single(handler.RequestLines));
        var body = JsonNode.Parse(handler.RequestBodies[0]!)!;
        Assert.Equal("embed-model", body["model"]!.GetValue<string>());
        Assert.Equal("退款政策", body["input"]!.GetValue<string>());
    }

    [Fact]
    public async Task TheApiKey_IsSentAsABearerToken()
    {
        var handler = StubHttpMessageHandler.Returning("""{"data":[{"embedding":[1]}]}""");

        await Embedder(handler, Profile(apiKey: "secret")).EmbedAsync("x", CancellationToken.None);

        Assert.Equal("Bearer secret", handler.AuthorizationHeaders[0]);
    }

    [Fact]
    public async Task AServerThatDoesNotSupportEmbeddings_GivesAModelCallExceptionWithTheStatusCode()
    {
        var handler = StubHttpMessageHandler.Returning("""{"error":"not supported"}""", HttpStatusCode.NotImplemented);

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Embedder(handler).EmbedAsync("x", CancellationToken.None));

        Assert.Equal(501, exception.StatusCode);
        Assert.Contains("501", exception.Message);
    }

    [Theory]
    [InlineData("不是 JSON")]
    [InlineData("""{"data":[]}""")]
    [InlineData("""{"data":[{"embedding":[]}]}""")]
    [InlineData("""{"data":[{"embedding":["a"]}]}""")]
    [InlineData("""{"other":1}""")]
    public async Task AReplyThatCannotBeRead_GivesAModelCallException(string reply)
    {
        await Assert.ThrowsAsync<ModelCallException>(() => Embedder(StubHttpMessageHandler.Returning(reply)).EmbedAsync("x", CancellationToken.None));
    }

    [Fact]
    public async Task ASlowServer_TimesOut_AsAModelCallException()
    {
        var handler = new StubHttpMessageHandler(async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return StubHttpMessageHandler.Json("{}");
        });

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Embedder(handler, Profile(timeoutSeconds: 1)).EmbedAsync("x", CancellationToken.None));

        Assert.True(exception.IsTimeout);
    }

    [Fact]
    public async Task ACancelledCall_ThrowsOperationCanceled_NotAModelCallException()
    {
        using var source = new CancellationTokenSource();
        var handler = new StubHttpMessageHandler(async (_, _, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), token);
            return StubHttpMessageHandler.Json("{}");
        });
        var call = Embedder(handler).EmbedAsync("x", source.Token);

        source.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);
    }

    [Fact]
    public async Task ConnectionFailures_AreMarked()
    {
        var handler = new StubHttpMessageHandler((_, _, _) => throw new HttpRequestException("连不上"));

        var exception = await Assert.ThrowsAsync<ModelCallException>(() => Embedder(handler).EmbedAsync("x", CancellationToken.None));

        Assert.True(exception.IsConnectionFailure);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new LlamaCppEmbedder(null!, Profile()));
        Assert.Throws<ArgumentNullException>(() => new LlamaCppEmbedder(new HttpClient(), null!));
    }
}
