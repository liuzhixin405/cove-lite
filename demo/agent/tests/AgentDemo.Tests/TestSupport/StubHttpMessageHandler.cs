using System.Net;
using System.Text;

namespace AgentDemo.Tests.TestSupport;

/// <summary>An <see cref="HttpMessageHandler"/> that answers from a function and records what it received.</summary>
public sealed class StubHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> _respond;

    /// <summary>Creates a handler that answers every request with <paramref name="respond"/>.</summary>
    public StubHttpMessageHandler(Func<HttpRequestMessage, string?, CancellationToken, Task<HttpResponseMessage>> respond)
    {
        _respond = respond;
    }

    /// <summary>Method and URL of every request, e.g. <c>POST http://x/v1/chat/completions</c>.</summary>
    public List<string> RequestLines { get; } = [];

    /// <summary>Body text of every request (null for requests without body).</summary>
    public List<string?> RequestBodies { get; } = [];

    /// <summary>Authorization header of every request.</summary>
    public List<string?> AuthorizationHeaders { get; } = [];

    /// <summary>A handler that always returns <paramref name="body"/> with <paramref name="status"/>.</summary>
    public static StubHttpMessageHandler Returning(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new((_, _, _) => Task.FromResult(Json(body, status)));

    /// <summary>A JSON response.</summary>
    public static HttpResponseMessage Json(string body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        lock (RequestLines)
        {
            RequestLines.Add($"{request.Method} {request.RequestUri}");
            RequestBodies.Add(body);
            AuthorizationHeaders.Add(request.Headers.Authorization?.ToString());
        }

        return await _respond(request, body, cancellationToken);
    }
}
