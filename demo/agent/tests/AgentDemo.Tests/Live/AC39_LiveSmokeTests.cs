using AgentDemo.Cli;
using AgentDemo.Core.Configuration;
using AgentDemo.Core.Llm;
using AgentDemo.Tests.TestSupport;
using Microsoft.Extensions.Configuration;

namespace AgentDemo.Tests.Live;

/// <summary>
/// AC-39: the whole agent against the real llama-server on localhost:8080, through the command line.
/// Excluded by default (<c>Category!=Live</c>); cove runs it by hand at the end of M2, M7 and M10.
/// </summary>
[Trait("Category", "Live")]
[Trait("AC", "AC-39")]
public class AC39_LiveSmokeTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public async Task Run_ReadsReadme_AndSummarisesItInOneSentence()
    {
        var options = LoadShippedOptions();
        await RequireServerAsync(options);
        options.Runtime.MaxTurns = 10;
        _workspace.WriteFile("README.md", "# 计算器\n\n这是一个只支持加减乘除的命令行计算器，用 C# 写成，没有第三方依赖。");

        var output = new StringWriter();
        var app = new CliApp(new StringReader(""), output, options, RepoPaths.PromptsDirectory);
        var exitCode = await app.RunAsync(
            ["run", "读取 README.md，用一句话总结", "--workspace", _workspace.Root, "--auto-approve"],
            CancellationToken.None);

        var text = output.ToString();
        Assert.True(exitCode == CliApp.ExitSuccess, $"退出码 {exitCode}，输出：\n{text}");
        Assert.Contains("→ read_file", text);
        Assert.Contains("[状态：Completed", text);
        var summary = text.Split('\n').First(line => !line.StartsWith("→") && !line.StartsWith("←") && !string.IsNullOrWhiteSpace(line));
        Assert.True(summary.Trim().Length > 5, $"总结为空或太短：{summary}");
    }

    private static AgentDemoOptions LoadShippedOptions()
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json", optional: false)
            .Build();
        var options = configuration.Get<AgentDemoOptions>()!;
        configuration.GetSection("Agent").Bind(options.Agent);
        return options;
    }

    private static async Task RequireServerAsync(AgentDemoOptions options)
    {
        var profile = options.Models.ResolveProfiles(options.Agent)[0];
        using var httpClient = new HttpClient();
        var model = new LlamaCppChatModel(httpClient, profile);
        if (!await model.IsAvailableAsync(CancellationToken.None))
        {
            Assert.Fail($"[环境] llama-server 不可达（{profile.BaseUrl}）");
        }
    }
}
