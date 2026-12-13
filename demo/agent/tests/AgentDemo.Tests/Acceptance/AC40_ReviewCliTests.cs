using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Cli;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>AC-40: the <c>review</c> command; without <c>--diff-file</c> it reviews <c>git diff HEAD</c> of the workspace (card C-24).</summary>
[Trait("AC", "AC-40")]
[Trait("Card", "C-24")]
public class AC40_ReviewCliTests : IDisposable
{
    private readonly ReplayCli _cli = new();

    public void Dispose()
    {
        _cli.Dispose();
    }

    private string Root => _cli.Workspace.Root;

    private void Git(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git") { WorkingDirectory = Root, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        var errorText = process.StandardError.ReadToEnd();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} 失败：{errorText}");
    }

    /// <summary>A git repository in the workspace with one committed file <c>a.cs</c>.</summary>
    private void CreateRepositoryWithOneCommit()
    {
        Git("init", "--quiet");
        Git("config", "user.email", "test@example.com");
        Git("config", "user.name", "test");
        Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Combine(Root, "a.cs"), "class A\n{\n}\n");
        Git("add", "a.cs");
        Git("commit", "--quiet", "-m", "first");
    }

    private static JsonObject Reply(object findings) => new() { ["content"] = JsonSerializer.Serialize(findings) };

    [Fact]
    public async Task WithoutADiffFile_TheWorkingTreeChangesAreReviewed_InSeverityOrder()
    {
        CreateRepositoryWithOneCommit();
        File.WriteAllText(Path.Combine(Root, "a.cs"), "class A\n{\n    void Drop() => System.IO.File.Delete(\"/\");\n}\n");
        var found = new object[]
        {
            new { severity = "P2", file = "a.cs", line = 3, issue = "命名不清楚", suggestion = "改名" },
            new { severity = "P0", file = "a.cs", line = 3, issue = "会删除根目录", suggestion = "去掉" },
            new { severity = "P1", file = "a.cs", line = 1, issue = "误报", suggestion = "无" }
        };
        // The reflection round keeps the real findings and drops the false positive.
        var kept = new object[] { found[0], found[1] };
        var script = new JsonArray(Reply(found), Reply(kept)).ToJsonString();

        var (exitCode, output) = await _cli.RunAsync(script, "", "review");

        Assert.Equal(CliApp.ExitTaskNotCompleted, exitCode);
        var p0 = output.IndexOf("## P0", StringComparison.Ordinal);
        var p2 = output.IndexOf("## P2", StringComparison.Ordinal);
        Assert.True(p0 >= 0 && p2 > p0, output);
        Assert.DoesNotContain("误报", output);
    }

    [Fact]
    public async Task ACleanWorkingTree_NeedsNoModelCall()
    {
        CreateRepositoryWithOneCommit();

        // An empty script: a model call would fail.
        var (exitCode, output) = await _cli.RunAsync("[]", "", "review");

        Assert.Equal(CliApp.ExitSuccess, exitCode);
        Assert.Contains("没有需要审查的改动", output);
    }

    [Fact]
    public async Task OutsideAGitRepository_IsAUsageError()
    {
        var (exitCode, output) = await _cli.RunAsync("[]", "", "review");

        Assert.Equal(CliApp.ExitUsageError, exitCode);
        Assert.Contains("拿不到 diff", output);
    }
}
