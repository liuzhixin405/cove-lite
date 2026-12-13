using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using AgentDemo.Core.Llm;

namespace AgentDemo.Core.Prompts;

/// <summary>Raised when the model never produced a reply that passed validation.</summary>
public sealed class StructuredOutputException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="message">What was wrong with the last reply.</param>
    /// <param name="lastRawResponse">The last reply text exactly as the model produced it.</param>
    public StructuredOutputException(string message, string lastRawResponse) : base(message)
    {
        LastRawResponse = lastRawResponse;
    }

    /// <summary>The last reply text exactly as the model produced it.</summary>
    public string LastRawResponse { get; }
}

/// <summary>
/// Asks a model for JSON, parses and validates it, and on failure sends the errors back so the model can fix its reply.
/// </summary>
public sealed class StructuredOutputRunner
{
    private readonly IChatModel _model;
    private readonly int _maxAttempts;

    /// <summary>
    /// Creates the runner; <paramref name="maxAttempts"/> counts the first try. A <c>null</c> model throws
    /// <see cref="ArgumentNullException"/>, fewer than 1 attempt <see cref="ArgumentOutOfRangeException"/> (with 0 the runner would
    /// throw <see cref="StructuredOutputException"/> without ever asking the model).
    /// </summary>
    public StructuredOutputRunner(IChatModel model, int maxAttempts = 2)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxAttempts, 1);
        _model = model;
        _maxAttempts = maxAttempts;
    }

    /// <summary>
    /// Sends <paramref name="messages"/> with <c>JsonMode</c> on, extracts the JSON (see <see cref="JsonExtraction"/>),
    /// deserializes it to <typeparamref name="T"/> (case-insensitive property names, enums as strings) and runs
    /// <paramref name="validate"/>, which returns error messages (empty list = valid).
    /// After a failed attempt the next request is: the original messages, the model's previous reply as an assistant
    /// message, and a user message <c>上一次的回复不符合要求：&lt;错误用“；”连接&gt;。请只输出修正后的 JSON。</c>.
    /// </summary>
    /// <exception cref="StructuredOutputException">All attempts failed.</exception>
    public async Task<T> RunAsync<T>(
        IReadOnlyList<ChatMessage> messages,
        Func<T, IReadOnlyList<string>> validate,
        CancellationToken cancellationToken)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter());

        var currentMessages = messages;
        string? lastRawResponse = null;
        List<string> lastErrors = [];

        for (int attempt = 0; attempt < _maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var request = new ChatRequest
            {
                Messages = currentMessages,
                JsonMode = true
            };
            var response = await _model.CompleteAsync(request, cancellationToken);
            lastRawResponse = response.Content;

            var errors = new List<string>();
            if (!JsonExtraction.TryExtract(response.Content, out JsonNode? node, out string extractionError))
            {
                errors.Add(extractionError);
            }
            else
            {
                T? value = default;
                try
                {
                    value = node.Deserialize<T>(options);
                }
                catch (JsonException exception)
                {
                    errors.Add($"JSON 结构不符合要求：{exception.Message}");
                }

                if (value is null && errors.Count == 0)
                {
                    errors.Add("JSON 结构不符合要求：反序列化结果为 null");
                }

                if (value is not null)
                {
                    var validationErrors = validate(value);
                    if (validationErrors.Count > 0)
                    {
                        errors.AddRange(validationErrors);
                    }
                    else
                    {
                        return value;
                    }
                }
            }

            lastErrors = errors;

            if (attempt < _maxAttempts - 1)
            {
                var retryMessages = new List<ChatMessage>(messages)
                {
                    ChatMessage.Assistant(response.Content),
                    ChatMessage.User($"上一次的回复不符合要求：{string.Join("；", errors)}。请只输出修正后的 JSON。")
                };
                currentMessages = retryMessages;
            }
        }

        throw new StructuredOutputException(string.Join("；", lastErrors), lastRawResponse ?? string.Empty);
    }
}
