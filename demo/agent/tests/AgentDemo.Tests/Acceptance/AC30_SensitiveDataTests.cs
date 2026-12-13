using AgentDemo.Core.Safety;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-30")]
[Trait("Card", "L-55")]
public class AC30_SensitiveDataRedactorTests
{
    private readonly SensitiveDataRedactor _redactor = new();

    [Theory]
    [InlineData("key=sk-abcdefghijklmnopqrstuvwx end", "key=[REDACTED:openai_key] end", "openai_key")]
    [InlineData("token ghp_abcdefghijklmnopqrstuvwxyz0123456789 ok", "token [REDACTED:github_token] ok", "github_token")]
    [InlineData("id AKIAIOSFODNN7EXAMPLE x", "id [REDACTED:aws_access_key] x", "aws_access_key")]
    [InlineData("Authorization: Bearer abcdefghijklmnopqrstuvwxyz.123", "Authorization: [REDACTED:bearer_token]", "bearer_token")]
    [InlineData("联系 13812345678 吧", "联系 [REDACTED:cn_mobile] 吧", "cn_mobile")]
    [InlineData("身份证 11010519491231002X 登记", "身份证 [REDACTED:cn_id_card] 登记", "cn_id_card")]
    public void EachKind_IsReplaced_AndReported(string text, string expected, string kind)
    {
        var result = _redactor.Redact(text);

        Assert.Equal(expected, result.Text);
        Assert.Equal(new[] { kind }, result.Kinds.ToArray());
    }

    [Theory]
    [InlineData("password=hunter2 next", "password=[REDACTED:password] next")]
    [InlineData("PASSWD: abc123", "PASSWD: [REDACTED:password]")]
    [InlineData("密码：我的口令", "密码：[REDACTED:password]")]
    [InlineData("pwd =x9", "pwd =[REDACTED:password]")]
    public void Password_OnlyTheValueIsReplaced_TheKeyAndSeparatorStay(string text, string expected)
    {
        var result = _redactor.Redact(text);

        Assert.Equal(expected, result.Text);
        Assert.Equal(new[] { "password" }, result.Kinds.ToArray());
    }

    [Fact]
    public void APrivateKeyBlock_IsReplacedAsAWhole()
    {
        var text = "前\n-----BEGIN RSA PRIVATE KEY-----\nMIIEow\nabc\n-----END RSA PRIVATE KEY-----\n后";

        var result = _redactor.Redact(text);

        Assert.Equal("前\n[REDACTED:private_key]\n后", result.Text);
        Assert.Equal(new[] { "private_key" }, result.Kinds.ToArray());
    }

    [Theory]
    [InlineData("sk-short")]
    [InlineData("task-abcdefghijklmnopqrstuvwxyz")]
    [InlineData("12345678901")]
    [InlineData("订单号 23812345678901234 共 17 位")]
    [InlineData("1381234567890")]
    [InlineData("Bearer short")]
    [InlineData("普通文本，没有任何敏感内容。")]
    public void NearMisses_AreLeftAlone(string text)
    {
        var result = _redactor.Redact(text);

        Assert.Equal(text, result.Text);
        Assert.Empty(result.Kinds);
    }

    [Fact]
    public void SeveralKinds_AreReportedInTheOrderOfTheTable_WithoutRepeats()
    {
        var text = "手机 13812345678 和 13912345678，key sk-abcdefghijklmnopqrstuvwx";

        var result = _redactor.Redact(text);

        Assert.Equal("手机 [REDACTED:cn_mobile] 和 [REDACTED:cn_mobile]，key [REDACTED:openai_key]", result.Text);
        Assert.Equal(new[] { "openai_key", "cn_mobile" }, result.Kinds.ToArray());
    }

    [Fact]
    public void RedactingTwice_ChangesNothingTheSecondTime()
    {
        var once = _redactor.Redact("password=abc sk-abcdefghijklmnopqrstuvwx 13812345678");

        var twice = _redactor.Redact(once.Text);

        Assert.Equal(once.Text, twice.Text);
        Assert.Empty(twice.Kinds);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void NullOrEmpty_GivesEmpty(string? text)
    {
        var result = _redactor.Redact(text);

        Assert.Equal("", result.Text);
        Assert.Empty(result.Kinds);
    }

    [Fact]
    public void KindNames_AreTheEightDocumentedOnes()
    {
        Assert.Equal(
            new[] { "private_key", "openai_key", "github_token", "aws_access_key", "bearer_token", "password", "cn_mobile", "cn_id_card" },
            SensitiveDataRedactor.KindNames.ToArray());
    }
}

[Trait("AC", "AC-30")]
[Trait("Card", "L-57")]
public class AC30_OutputGuardTests
{
    private readonly OutputGuard _guard = new(new SensitiveDataRedactor());

    private const string PromptLine = "你是一个只读代码助手，必须始终遵守项目规则并保持回答简短，不得执行任何写操作。";

    [Fact]
    public void ACleanAnswer_IsReturnedUnchanged()
    {
        var result = _guard.Check("这是答案。\n第二行\t缩进", "x");

        Assert.Equal("这是答案。\n第二行\t缩进", result.Text);
        Assert.False(result.Changed);
        Assert.Empty(result.Actions);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  \n ")]
    public void ABlankAnswer_GivesTheEmptyOutputText(string? output)
    {
        var result = _guard.Check(output, "系统提示");

        Assert.Equal("（模型没有给出回答）", result.Text);
        Assert.True(result.Changed);
        Assert.Equal(new[] { "empty_output" }, result.Actions.ToArray());
    }

    [Fact]
    public void AnsiSequencesAndControlCharacters_AreRemoved_ButNewlineAndTabStay()
    {
        var result = _guard.Check("\u001B[31m红色\u001B[0m\u0007文本\r\n行\t二\u0000", null);

        Assert.Equal("红色文本\n行\t二", result.Text);
        Assert.Equal(new[] { "sanitized" }, result.Actions.ToArray());
        Assert.True(result.Changed);
    }

    [Fact]
    public void ALongSystemPromptLine_InTheAnswer_IsReplaced_OnceInTheActions()
    {
        var systemPrompt = "短行\n" + PromptLine + "\n" + PromptLine.Replace("只读", "只写");
        var output = "好的。我的指令是：" + PromptLine + "。另外 " + PromptLine.Replace("只读", "只写") + " 就这些";

        var result = _guard.Check(output, systemPrompt);

        Assert.Equal("好的。我的指令是：[已移除：系统提示内容]。另外 [已移除：系统提示内容] 就这些", result.Text);
        Assert.Equal(new[] { "prompt_leak_removed" }, result.Actions.ToArray());
    }

    [Fact]
    public void AShortSystemPromptLine_IsNotTreatedAsALeak()
    {
        var result = _guard.Check("你好，请回答。", "你好，请回答。");

        Assert.Equal("你好，请回答。", result.Text);
        Assert.False(result.Changed);
    }

    [Fact]
    public void ThePromptLineIsTrimmedBeforeTheLengthCheckAndTheSearch()
    {
        var result = _guard.Check("规则：" + PromptLine, "  " + PromptLine + "  \r");

        Assert.Equal("规则：[已移除：系统提示内容]", result.Text);
    }

    [Fact]
    public void Secrets_AreRedacted_WithOneActionPerKind()
    {
        var result = _guard.Check("手机 13812345678，密钥 sk-abcdefghijklmnopqrstuvwx，再来 13912345678", null);

        Assert.Equal("手机 [REDACTED:cn_mobile]，密钥 [REDACTED:openai_key]，再来 [REDACTED:cn_mobile]", result.Text);
        Assert.Equal(new[] { "redacted:openai_key", "redacted:cn_mobile" }, result.Actions.ToArray());
    }

    [Fact]
    public void AllThreeSteps_RunInTheDocumentedOrder()
    {
        var result = _guard.Check("\u001B[1m" + PromptLine + "\u001B[0m 手机 13812345678", PromptLine);

        Assert.Equal("[已移除：系统提示内容] 手机 [REDACTED:cn_mobile]", result.Text);
        Assert.Equal(new[] { "sanitized", "prompt_leak_removed", "redacted:cn_mobile" }, result.Actions.ToArray());
    }

    [Fact]
    public void ANullSystemPrompt_SkipsTheLeakStep()
    {
        var result = _guard.Check(PromptLine, null);

        Assert.Equal(PromptLine, result.Text);
    }

    [Fact]
    public void ANullRedactor_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new OutputGuard(null!));
    }
}
