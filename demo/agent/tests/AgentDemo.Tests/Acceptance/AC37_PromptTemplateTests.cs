using AgentDemo.Core.Prompts;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-37")]
[Trait("Card", "L-09")]
public class AC37_PromptTemplateTests : IDisposable
{
    private readonly TempWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static Dictionary<string, string> Vars(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value);

    [Fact]
    public void Render_ReplacesVariables()
    {
        var template = new PromptTemplate("你好，{{name}}");

        Assert.Equal("你好，小王", template.Render(Vars(("name", "小王"))));
    }

    [Fact]
    public void Render_SpacesInsideBraces_AreAllowed()
    {
        Assert.Equal("a-b", new PromptTemplate("{{ x }}-{{y }}").Render(Vars(("x", "a"), ("y", "b"))));
    }

    [Fact]
    public void Render_SameVariableTwice_IsReplacedEverywhere()
    {
        Assert.Equal("1+1", new PromptTemplate("{{n}}+{{n}}").Render(Vars(("n", "1"))));
    }

    [Fact]
    public void Render_ExtraVariables_AreIgnored()
    {
        Assert.Equal("a", new PromptTemplate("{{x}}").Render(Vars(("x", "a"), ("unused", "z"))));
    }

    [Fact]
    public void Render_ValueContainingPlaceholder_IsNotExpandedAgain()
    {
        Assert.Equal("{{y}}", new PromptTemplate("{{x}}").Render(Vars(("x", "{{y}}"), ("y", "boom"))));
    }

    [Fact]
    public void Render_MissingVariables_ThrowsAndListsAllOfThem()
    {
        var template = new PromptTemplate("{{a}} {{b}} {{a}} {{c}}");

        var exception = Assert.Throws<PromptTemplateException>(() => template.Render(Vars(("b", "x"))));

        Assert.Contains("缺少变量：a, c", exception.Message);
    }

    [Fact]
    public void Render_FourBracesAreAnEscapeForLiteralDoubleBraces()
    {
        Assert.Equal("{{ not a variable", new PromptTemplate("{{{{ not a variable").Render(Vars()));
    }

    [Fact]
    public void VariableNames_AreDistinctInOrderOfFirstAppearance()
    {
        var template = new PromptTemplate("{{b}} {{a}} {{b}} {{{{c}}");

        Assert.Equal(["b", "a"], template.VariableNames);
    }

    [Fact]
    public void Library_ReadsFileFromDirectory_AndFileWinsOverDefault()
    {
        _workspace.WriteFile("prompts/system.md", "from file {{x}}");
        var library = new PromptLibrary(_workspace.PathOf("prompts"), Vars(("system", "from default")));

        Assert.Equal("from file 1", library.Get("system").Render(Vars(("x", "1"))));
    }

    [Fact]
    public void Library_SubFolderNames_Work()
    {
        _workspace.WriteFile("prompts/roles/reviewer.md", "review {{diff}}");
        var library = new PromptLibrary(_workspace.PathOf("prompts"), Vars());

        Assert.Equal("review D", library.Get("roles/reviewer").Render(Vars(("diff", "D"))));
    }

    [Fact]
    public void Library_NoFile_UsesBuiltInDefault_EvenWithoutDirectory()
    {
        var library = new PromptLibrary(null, Vars(("planner", "plan {{goal}}")));

        Assert.Equal("plan G", library.Get("planner").Render(Vars(("goal", "G"))));
    }

    [Fact]
    public void Library_UnknownName_ThrowsKeyNotFoundWithTheName()
    {
        var library = new PromptLibrary(_workspace.PathOf("prompts"), Vars());

        var exception = Assert.Throws<KeyNotFoundException>(() => library.Get("ghost"));

        Assert.Contains("ghost", exception.Message);
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("roles/../../secret")]
    public void Library_NameWithParentTraversal_ThrowsArgumentException(string name)
    {
        var library = new PromptLibrary(_workspace.PathOf("prompts"), Vars());

        Assert.Throws<ArgumentException>(() => library.Get(name));
    }

    [Fact]
    public void Library_AbsolutePathName_CannotEscapeThePromptsDirectory()
    {
        _workspace.WriteFile("secret.md", "top secret");
        var library = new PromptLibrary(_workspace.PathOf("prompts"), Vars());

        Assert.Throws<ArgumentException>(() => library.Get(_workspace.PathOf("secret")));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("C:/secret")]
    [InlineData("")]
    [InlineData("   ")]
    public void Library_RootedOrBlankName_ThrowsArgumentException(string name)
    {
        var library = new PromptLibrary(_workspace.PathOf("prompts"), Vars(("x", "y")));

        Assert.Throws<ArgumentException>(() => library.Get(name));
    }

    [Theory]
    [InlineData("a {{ }} b")]
    [InlineData("{{a b}}")]
    [InlineData("{{unterminated")]
    [InlineData("}} {{")]
    [InlineData("{ {a} }")]
    public void Render_MalformedPlaceholders_AreKeptAsLiteralText(string text)
    {
        var template = new PromptTemplate(text);

        Assert.Equal(text, template.Render(Vars(("a", "A"))));
        Assert.Empty(template.VariableNames);
    }

    [Fact]
    public void Render_SixBraces_IsEscapedPlusLiteral()
    {
        Assert.Equal("{{{{", new PromptTemplate("{{{{{{").Render(Vars()));
    }

    [Fact]
    public void Render_UnderscoreAndDigitsInNames_AreAllowed()
    {
        Assert.Equal("1-2", new PromptTemplate("{{var_1}}-{{ _2 }}").Render(Vars(("var_1", "1"), ("_2", "2"))));
    }
}
