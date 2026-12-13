using AgentDemo.Core.Memory;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-13")]
[Trait("Card", "L-22")]
public class AC13_SessionStateTests
{
    private static SessionState CreateState() => new(
        new Dictionary<string, string> { ["topic"] = "rag" },
        new Dictionary<string, string> { ["lang"] = "zh" },
        new Dictionary<string, string> { ["version"] = "1" });

    private static Dictionary<string, string?> Delta(params (string Key, string? Value)[] changes) =>
        changes.ToDictionary(change => change.Key, change => change.Value);

    [Fact]
    public void Get_LooksInTheScopeOfThePrefix()
    {
        var state = CreateState();

        Assert.Equal("rag", state.Get("topic"));
        Assert.Equal("zh", state.Get("user:lang"));
        Assert.Equal("1", state.Get("app:version"));
        Assert.Null(state.Get("lang"));
        Assert.Null(state.Get("user:topic"));
        Assert.Null(state.Get("temp:x"));
    }

    [Fact]
    public void View_ShowsEveryScopeWithItsPrefix()
    {
        var view = CreateState().ApplyDelta(Delta(("temp:x", "1"))).View();

        Assert.Equal(
            new Dictionary<string, string> { ["topic"] = "rag", ["user:lang"] = "zh", ["app:version"] = "1", ["temp:x"] = "1" }
                .OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList(),
            view.OrderBy(pair => pair.Key, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public void View_IsACopy_ChangingItDoesNotChangeTheState()
    {
        var state = CreateState();

        var view = (IDictionary<string, string>)state.View();
        view["topic"] = "changed";
        view["user:lang"] = "en";

        Assert.Equal("rag", state.Get("topic"));
        Assert.Equal("zh", state.Get("user:lang"));
        Assert.Equal("rag", state.View()["topic"]);
    }

    [Fact]
    public void Scopes_AreCopies_AndHideThePrefix()
    {
        var sessionScope = new Dictionary<string, string> { ["topic"] = "rag" };
        var state = new SessionState(sessionScope, new Dictionary<string, string> { ["lang"] = "zh" }, new Dictionary<string, string>());

        sessionScope["topic"] = "changed";
        ((IDictionary<string, string>)state.UserScope)["lang"] = "en";

        Assert.Equal("rag", state.SessionScope["topic"]);
        Assert.Equal("zh", state.UserScope["lang"]);
        Assert.Empty(state.AppScope);
    }

    [Fact]
    public void ApplyDelta_SendsEachKeyToItsScope_AndLeavesTheOldStateAlone()
    {
        var state = CreateState();

        var changed = state.ApplyDelta(Delta(("user:lang", "en"), ("app:version", "2"), ("topic", "agents"), ("user:name", "小王")));

        Assert.Equal("en", changed.UserScope["lang"]);
        Assert.Equal("小王", changed.UserScope["name"]);
        Assert.Equal("2", changed.AppScope["version"]);
        Assert.Equal("agents", changed.SessionScope["topic"]);
        Assert.Equal("zh", state.Get("user:lang"));
        Assert.Null(state.Get("user:name"));
        Assert.Equal("1", state.Get("app:version"));
        Assert.Equal("rag", state.Get("topic"));
    }

    [Fact]
    public void ApplyDelta_NullValueDeletesTheKey()
    {
        var changed = CreateState().ApplyDelta(Delta(("topic", null), ("user:lang", null), ("app:missing", null)));

        Assert.Null(changed.Get("topic"));
        Assert.Null(changed.Get("user:lang"));
        Assert.Empty(changed.SessionScope);
        Assert.Empty(changed.UserScope);
    }

    [Fact]
    public void Temp_IsReadableAfterApplyDelta_ButNotInTheSessionScope_AndGoneAfterWithoutTemp()
    {
        var withTemp = CreateState().ApplyDelta(Delta(("temp:x", "1")));

        Assert.Equal("1", withTemp.Get("temp:x"));
        Assert.DoesNotContain("temp:x", withTemp.SessionScope.Keys);
        Assert.DoesNotContain("x", withTemp.SessionScope.Keys);

        var withoutTemp = withTemp.WithoutTemp();

        Assert.Null(withoutTemp.Get("temp:x"));
        Assert.DoesNotContain("temp:x", withoutTemp.View().Keys);
        Assert.Equal("1", withTemp.Get("temp:x"));
        Assert.Equal("rag", withoutTemp.Get("topic"));
    }

    [Fact]
    public void Temp_CanBeOverwrittenAndDeleted()
    {
        var state = CreateState().ApplyDelta(Delta(("temp:x", "1"))).ApplyDelta(Delta(("temp:x", "2"), ("temp:y", "3")));
        Assert.Equal("2", state.Get("temp:x"));

        var deleted = state.ApplyDelta(Delta(("temp:x", null)));

        Assert.Null(deleted.Get("temp:x"));
        Assert.Equal("3", deleted.Get("temp:y"));
    }
}
