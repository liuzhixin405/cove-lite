using System.Text.Json.Nodes;
using AgentDemo.Core.Configuration;

namespace AgentDemo.Tests.TestSupport;

/// <summary>
/// The command line with two real HTTP model profiles on a <see cref="FakeOpenAiServer"/>: <c>strong</c> (model
/// <see cref="StrongModel"/>, the default) and <c>fast</c> (model <see cref="FastModel"/>). Tests read the requests the server got.
/// </summary>
public sealed class LocalModelCli : IDisposable
{
    public const string StrongModel = "big-model";
    public const string FastModel = "small-model";

    public LocalModelCli()
    {
        Options.Models.Profiles =
        [
            new ModelProfileOptions { Name = "strong", BaseUrl = Server.BaseUrl, Model = StrongModel, Tier = "strong", TimeoutSeconds = 10 },
            new ModelProfileOptions { Name = "fast", BaseUrl = Server.BaseUrl, Model = FastModel, Tier = "fast", TimeoutSeconds = 10 }
        ];
        Options.Models.DefaultProfile = "strong";
        Cli = new ReplayCli(Options);
    }

    public FakeOpenAiServer Server { get; } = new();

    /// <summary>The configuration of every run; tests may change it before running.</summary>
    public AgentDemoOptions Options { get; } = new();

    public ReplayCli Cli { get; }

    /// <summary>Runs the command line (no replay script: the models answer over HTTP).</summary>
    public Task<(int ExitCode, string Output)> RunAsync(string input, params string[] args) => Cli.RunAsync(null, input, args);

    /// <summary>The text of every message of a request body.</summary>
    public static IEnumerable<string> MessageTexts(JsonNode body) =>
        body["messages"]!.AsArray().Select(message => (string?)message!["content"] ?? "");

    /// <summary>The system message of a request body.</summary>
    public static string SystemPromptOf(JsonNode body) => (string)body["messages"]![0]!["content"]!;

    /// <summary>Whether any message of the request contains <paramref name="text"/>.</summary>
    public static bool Mentions(JsonNode body, string text) => MessageTexts(body).Any(message => message.Contains(text, StringComparison.Ordinal));

    public void Dispose()
    {
        Cli.Dispose();
        Server.Dispose();
    }
}
