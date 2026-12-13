using AgentDemo.Core.Memory;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-42")]
[Trait("Card", "L-29")]
public class AC42_ProjectInstructionsTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    [Fact]
    public void FirstExistingFile_InTheOrderGiven_IsReturned()
    {
        _workspace.WriteFile("AGENTS.md", "来自 AGENTS");
        _workspace.WriteFile("AGENT.md", "来自 AGENT");

        Assert.Equal("来自 AGENT", ProjectInstructions.Load(_workspace.Root, ["AGENT.md", "AGENTS.md"]));
        Assert.Equal("来自 AGENTS", ProjectInstructions.Load(_workspace.Root, ["AGENTS.md", "AGENT.md"]));
    }

    [Fact]
    public void ASecondNameIsUsed_WhenTheFirstDoesNotExist()
    {
        _workspace.WriteFile("AGENTS.md", "来自 AGENTS");

        Assert.Equal("来自 AGENTS", ProjectInstructions.Load(_workspace.Root, ["AGENT.md", "AGENTS.md"]));
    }

    [Fact]
    public void NoFile_ReturnsNull()
    {
        Assert.Null(ProjectInstructions.Load(_workspace.Root, ["AGENT.md", "AGENTS.md"]));
        Assert.Null(ProjectInstructions.Load(_workspace.Root, []));
    }

    [Fact]
    public void ATextOverTheLimit_IsCutAndSaysHowLongItWas()
    {
        _workspace.WriteFile("AGENT.md", new string('字', 8100));

        var text = ProjectInstructions.Load(_workspace.Root, ["AGENT.md"])!;

        Assert.Equal(new string('字', 8000) + "…（已截断，原文 8100 字符）", text);
    }

    [Fact]
    public void ATextExactlyAtTheLimit_IsNotCut_AndTheLimitCanBeChosen()
    {
        _workspace.WriteFile("AGENT.md", "12345");

        Assert.Equal("12345", ProjectInstructions.Load(_workspace.Root, ["AGENT.md"], maxCharacters: 5));
        Assert.Equal("123…（已截断，原文 5 字符）", ProjectInstructions.Load(_workspace.Root, ["AGENT.md"], maxCharacters: 3));
    }

    [Fact]
    public void AnEmptyFile_GivesAnEmptyString_NotNull()
    {
        _workspace.WriteFile("AGENT.md", "");

        Assert.Equal("", ProjectInstructions.Load(_workspace.Root, ["AGENT.md"]));
    }

    [Fact]
    public void AFileThatCannotBeRead_ReturnsNull()
    {
        Directory.CreateDirectory(_workspace.PathOf("AGENT.md"));

        Assert.Null(ProjectInstructions.Load(_workspace.Root, ["AGENT.md"]));
    }

    [Fact]
    public void ANameThatLeavesTheWorkspace_IsIgnored()
    {
        _workspace.WriteFile("AGENT.md", "里面");
        var outside = Path.Combine(_workspace.Root, "..", Path.GetFileName(_workspace.Root) + "-outside.md");
        File.WriteAllText(outside, "外面");
        try
        {
            Assert.Equal("里面", ProjectInstructions.Load(_workspace.Root, ["../" + Path.GetFileName(outside), "AGENT.md"]));
        }
        finally
        {
            File.Delete(outside);
        }
    }
}
