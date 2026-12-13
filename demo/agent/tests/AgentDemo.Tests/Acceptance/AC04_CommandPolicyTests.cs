using AgentDemo.Core.Configuration;
using AgentDemo.Core.Safety;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-04")]
[Trait("Card", "C-15")]
public class AC04_CommandPolicyTests
{
    private static CommandPolicy Policy(params string[] allowed) =>
        new(new SafetyOptions { AllowedCommands = allowed.ToList() });

    [Theory]
    [InlineData("dotnet", "--version")]
    [InlineData("DOTNET", "test", "--filter", "Card=C-15")]
    [InlineData("dotnet.exe", "build")]
    [InlineData("git", "status", "--short")]
    public void AnAllowedProgram_IsAllowed_WithOrdinaryArguments(params string[] argv)
    {
        var decision = Policy("dotnet", "git").Check(argv);

        Assert.True(decision.Allowed);
        Assert.Null(decision.Reason);
    }

    [Theory]
    [InlineData("powershell", "-c", "Get-ChildItem")]
    [InlineData("pwsh", "-c", "ls")]
    [InlineData("cmd", "/c", "dir")]
    [InlineData("CMD.EXE", "/c", "dir")]
    [InlineData("bash", "-c", "ls")]
    [InlineData("sh", "-c", "ls")]
    [InlineData("zsh", "-c", "ls")]
    [InlineData("fish", "-c", "ls")]
    [InlineData("cscript", "a.vbs")]
    [InlineData("WScript.exe", "a.js")]
    [InlineData("mshta", "a.hta")]
    [InlineData("env", "bash", "-c", "ls")]
    [InlineData("wsl", "ls")]
    [InlineData("busybox", "sh")]
    public void Interpreters_AreDenied_EvenWhenTheyAreOnTheAllowList(params string[] argv)
    {
        var decision = Policy(argv[0], "dotnet").Check(argv);

        Assert.False(decision.Allowed);
        Assert.Contains("解释器", decision.Reason);
    }

    [Fact]
    public void AProgramThatIsNotOnTheAllowList_IsDenied_AndNamed()
    {
        var decision = Policy("dotnet").Check(["curl", "http://example.com"]);

        Assert.False(decision.Allowed);
        Assert.Contains("不在允许列表", decision.Reason);
        Assert.Contains("curl", decision.Reason);
    }

    [Theory]
    [InlineData("test;rm")]
    [InlineData("a|b")]
    [InlineData("a&b")]
    [InlineData("a>out.txt")]
    [InlineData("a<in.txt")]
    [InlineData("a`b")]
    [InlineData("$(whoami)")]
    [InlineData("a\nb")]
    [InlineData("a\rb")]
    public void ShellSyntaxInAnArgument_IsDenied(string argument)
    {
        var decision = Policy("dotnet").Check(["dotnet", argument]);

        Assert.False(decision.Allowed);
        Assert.Contains("shell 元字符", decision.Reason);
    }

    [Fact]
    public void AProgramNameWithADirectory_IsDenied()
    {
        // The reason matters: on Linux "C:\tools\dotnet.exe" has no directory separator, but it must still be refused for its path.
        foreach (var executable in new[] { "C:\\tools\\dotnet.exe", "./dotnet", "../dotnet" })
        {
            var decision = Policy("dotnet").Check([executable, "--version"]);
            Assert.False(decision.Allowed, executable);
            Assert.Contains("不能带路径", decision.Reason);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public void ABlankProgram_IsDenied(string program)
    {
        Assert.False(Policy("dotnet").Check([program]).Allowed);
    }

    [Fact]
    public void AnEmptyList_IsDenied()
    {
        Assert.False(Policy("dotnet").Check([]).Allowed);
    }

    [Fact]
    public void TheAllowListIsReadAtCreation_WithoutExtensionsAndIgnoringCase()
    {
        var policy = Policy("DotNet.exe");

        Assert.True(policy.Check(["dotnet", "--info"]).Allowed);
    }

    [Fact]
    public void NullArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new CommandPolicy(null!));
        Assert.Throws<ArgumentNullException>(() => Policy("dotnet").Check(null!));
    }
}
