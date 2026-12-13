using AgentDemo.Core.Memory;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

/// <summary>
/// The contract of <see cref="ISessionService"/> (AC-13). The subclasses run the same tests against the in-memory
/// service (L-23) and the JSON file service (L-24).
/// </summary>
public abstract class SessionServiceContractTests : IDisposable
{
    protected const string App = "agentdemo";

    protected SessionServiceContractTests()
    {
        Clock = new ManualTimeProvider();
        Workspace = new TempWorkspace();
    }

    protected ManualTimeProvider Clock { get; }

    protected TempWorkspace Workspace { get; }

    public void Dispose() => Workspace.Dispose();

    /// <summary>Creates a service over the shared storage; called again to simulate a restart.</summary>
    protected abstract ISessionService CreateService();

    /// <summary>Whether a second instance sees the data of the first (false for the in-memory service).</summary>
    protected abstract bool SurvivesNewInstance { get; }

    protected static SessionEvent Event(string id, string author, string content, params (string Key, string? Value)[] delta) => new()
    {
        Id = id,
        Author = author,
        Timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, int.Parse(id.TrimStart('e')), TimeSpan.Zero),
        Content = content,
        StateDelta = delta.ToDictionary(change => change.Key, change => change.Value)
    };

    [Fact]
    public async Task Create_GeneratesAnIdWhenNoneIsGiven_AndStartsEmpty()
    {
        var service = CreateService();

        var first = await service.CreateAsync(App, "u1", null, CancellationToken.None);
        var second = await service.CreateAsync(App, "u1", "", CancellationToken.None);

        Assert.Equal(32, first.Id.Length);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Empty(first.Events);
        Assert.Equal(Clock.GetUtcNow(), first.LastUpdateTime);
        Assert.Equal((App, "u1"), (first.AppName, first.UserId));
    }

    [Fact]
    public async Task Create_SameIdTwice_Throws_ButTheSameIdOfAnotherUserIsFine()
    {
        var service = CreateService();
        await service.CreateAsync(App, "u1", "s1", CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateAsync(App, "u1", "s1", CancellationToken.None));
        var otherUser = await service.CreateAsync(App, "u2", "s1", CancellationToken.None);

        Assert.Equal("s1", otherUser.Id);
    }

    [Theory]
    [InlineData("", "u1")]
    [InlineData(" ", "u1")]
    [InlineData("agentdemo", "")]
    public async Task Create_BlankAppOrUser_Throws(string appName, string userId)
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => CreateService().CreateAsync(appName, userId, "s1", CancellationToken.None));
    }

    [Fact]
    public async Task Append_StoresTheEvent_AndAppliesTheDeltaToEveryScope_ButNotTemp()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        Clock.Advance(TimeSpan.FromMinutes(5));

        var updated = await service.AppendEventAsync(
            session,
            Event("e1", "user", "你好", ("user:lang", "zh"), ("app:version", "1"), ("temp:x", "1"), ("topic", "rag")),
            CancellationToken.None);

        Assert.Equal(new[] { "e1" }, updated.Events.Select(e => e.Id).ToArray());
        Assert.Equal(Clock.GetUtcNow(), updated.LastUpdateTime);

        var reloaded = (await service.GetAsync(App, "u1", "s1", CancellationToken.None))!;
        var state = await service.GetStateAsync(reloaded, CancellationToken.None);
        Assert.Equal("rag", state.Get("topic"));
        Assert.Equal("zh", state.Get("user:lang"));
        Assert.Equal("1", state.Get("app:version"));
        Assert.Null(state.Get("temp:x"));
        Assert.Single(reloaded.Events);
        Assert.Equal("你好", reloaded.Events[0].Content);
    }

    [Fact]
    public async Task UserScope_IsSharedByTheUsersSessions_AndAppScopeByEveryone_ButNotAcrossUsers()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "x", ("user:lang", "zh"), ("app:version", "1"), ("topic", "rag")), CancellationToken.None);

        var sameUserNewSession = await service.CreateAsync(App, "u1", "s2", CancellationToken.None);
        var otherUserSession = await service.CreateAsync(App, "u2", "s1", CancellationToken.None);
        var sameUserState = await service.GetStateAsync(sameUserNewSession, CancellationToken.None);
        var otherUserState = await service.GetStateAsync(otherUserSession, CancellationToken.None);

        Assert.Equal("zh", sameUserState.Get("user:lang"));
        Assert.Null(sameUserState.Get("topic"));
        Assert.Equal("1", otherUserState.Get("app:version"));
        Assert.Null(otherUserState.Get("user:lang"));
        Assert.Null(otherUserState.Get("topic"));
    }

    [Fact]
    public async Task AppScope_IsSeparatePerApplication()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "x", ("app:version", "1")), CancellationToken.None);

        var otherApp = await service.CreateAsync("other", "u1", "s1", CancellationToken.None);

        Assert.Null((await service.GetStateAsync(otherApp, CancellationToken.None)).Get("app:version"));
    }

    [Fact]
    public async Task Append_KeepsEventOrder_AndANullDeltaValueDeletes()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "a", ("topic", "rag"), ("user:name", "小王")), CancellationToken.None);
        await service.AppendEventAsync(session, Event("e2", "assistant", "b", ("topic", null), ("user:name", null)), CancellationToken.None);

        var reloaded = (await service.GetAsync(App, "u1", "s1", CancellationToken.None))!;
        var state = await service.GetStateAsync(reloaded, CancellationToken.None);

        Assert.Equal(new[] { "e1", "e2" }, reloaded.Events.Select(e => e.Id).ToArray());
        Assert.Equal(new[] { "user", "assistant" }, reloaded.Events.Select(e => e.Author).ToArray());
        Assert.Null(state.Get("topic"));
        Assert.Null(state.Get("user:name"));
    }

    [Fact]
    public async Task Append_ToAStaleSessionObject_StillAddsToTheStoredSession()
    {
        var service = CreateService();
        var stale = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(stale, Event("e1", "user", "a"), CancellationToken.None);

        var updated = await service.AppendEventAsync(stale, Event("e2", "user", "b"), CancellationToken.None);

        Assert.Equal(new[] { "e1", "e2" }, updated.Events.Select(e => e.Id).ToArray());
    }

    [Fact]
    public async Task Append_ToAMissingSession_Throws()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.DeleteAsync(App, "u1", "s1", CancellationToken.None);

        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.AppendEventAsync(session, Event("e1", "user", "a"), CancellationToken.None));
    }

    [Fact]
    public async Task Get_MissingSession_ReturnsNull()
    {
        Assert.Null(await CreateService().GetAsync(App, "u1", "nope", CancellationToken.None));
    }

    [Fact]
    public async Task Delete_RemovesTheSessionAndItsScope_ButKeepsUserAndAppState()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "x", ("user:lang", "zh"), ("topic", "rag")), CancellationToken.None);

        await service.DeleteAsync(App, "u1", "s1", CancellationToken.None);
        await service.DeleteAsync(App, "u1", "never-existed", CancellationToken.None);
        Assert.Null(await service.GetAsync(App, "u1", "s1", CancellationToken.None));
        var recreated = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        var state = await service.GetStateAsync(recreated, CancellationToken.None);

        Assert.Empty(recreated.Events);
        Assert.Null(state.Get("topic"));
        Assert.Equal("zh", state.Get("user:lang"));
    }

    [Fact]
    public async Task List_ReturnsTheUsersSessions_MostRecentlyChangedFirst()
    {
        var service = CreateService();
        var older = await service.CreateAsync(App, "u1", "older", CancellationToken.None);
        Clock.Advance(TimeSpan.FromMinutes(1));
        await service.CreateAsync(App, "u1", "newer", CancellationToken.None);
        await service.CreateAsync(App, "u2", "someone-else", CancellationToken.None);
        Clock.Advance(TimeSpan.FromMinutes(1));
        await service.AppendEventAsync(older, Event("e1", "user", "x"), CancellationToken.None);

        var sessions = await service.ListAsync(App, "u1", CancellationToken.None);

        Assert.Equal(new[] { "older", "newer" }, sessions.Select(s => s.Id).ToArray());
    }

    [Fact]
    public async Task GetState_ReturnsACopy_SoStateOnlyChangesThroughEvents()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "x", ("topic", "rag"), ("user:lang", "zh")), CancellationToken.None);

        var state = await service.GetStateAsync(session, CancellationToken.None);
        var view = (IDictionary<string, string>)state.View();
        view["topic"] = "changed";
        view["user:lang"] = "en";
        var again = await service.GetStateAsync(session, CancellationToken.None);

        Assert.Equal("rag", again.Get("topic"));
        Assert.Equal("zh", again.Get("user:lang"));
    }

    [Fact]
    public async Task ParallelAppends_AreAllKept()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);

        await Task.WhenAll(Enumerable.Range(1, 30).Select(number =>
            service.AppendEventAsync(session, Event($"e{number}", "user", $"m{number}", ($"k{number}", "v"), ("user:counter", number.ToString())), CancellationToken.None)));

        var reloaded = (await service.GetAsync(App, "u1", "s1", CancellationToken.None))!;
        var state = await service.GetStateAsync(reloaded, CancellationToken.None);
        Assert.Equal(30, reloaded.Events.Count);
        Assert.Equal(30, reloaded.Events.Select(e => e.Id).Distinct().Count());
        Assert.Equal(30, state.SessionScope.Count);
    }

    [Fact]
    public async Task AFreshInstance_SeesTheDataOfTheFirst_OnlyWhenThePersistenceSaysSo()
    {
        var first = CreateService();
        var session = await first.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await first.AppendEventAsync(session, Event("e1", "user", "你好", ("topic", "rag"), ("user:lang", "zh"), ("temp:x", "1")), CancellationToken.None);

        var second = CreateService();
        var loaded = await second.GetAsync(App, "u1", "s1", CancellationToken.None);

        if (!SurvivesNewInstance)
        {
            Assert.Null(loaded);
            return;
        }

        Assert.NotNull(loaded);
        var singleEvent = Assert.Single(loaded.Events);
        Assert.Equal(("e1", "user", "你好"), (singleEvent.Id, singleEvent.Author, singleEvent.Content));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 1, TimeSpan.Zero), singleEvent.Timestamp);
        var state = await second.GetStateAsync(loaded, CancellationToken.None);
        Assert.Equal("rag", state.Get("topic"));
        Assert.Equal("zh", state.Get("user:lang"));
        Assert.Null(state.Get("temp:x"));

        await second.DeleteAsync(App, "u1", "s1", CancellationToken.None);
        Assert.Null(await CreateService().GetAsync(App, "u1", "s1", CancellationToken.None));
    }
}

[Trait("AC", "AC-13")]
[Trait("Card", "L-23")]
public class AC13_InMemorySessionServiceTests : SessionServiceContractTests
{
    protected override bool SurvivesNewInstance => false;

    protected override ISessionService CreateService() => new InMemorySessionService(Clock);
}

[Trait("AC", "AC-13")]
[Trait("Card", "L-24")]
public class AC13_JsonFileSessionServiceTests : SessionServiceContractTests
{
    protected override bool SurvivesNewInstance => true;

    protected override ISessionService CreateService() => new JsonFileSessionService(Path.Combine(Workspace.Root, ".agent"), Clock);

    [Fact]
    public async Task EveryFileIsWrittenCompletely_NoTmpFileStaysBehind()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "x", ("user:lang", "zh"), ("app:version", "1")), CancellationToken.None);

        var files = Directory.GetFiles(Path.Combine(Workspace.Root, ".agent"), "*", SearchOption.AllDirectories);

        Assert.NotEmpty(files);
        Assert.DoesNotContain(files, file => file.EndsWith(".tmp", StringComparison.Ordinal));
        Assert.All(files, file => Assert.True(File.ReadAllText(file).TrimStart().StartsWith('{')));
    }

    [Fact]
    public async Task ACorruptSessionFile_ThrowsInvalidDataExceptionWithThePath()
    {
        var service = CreateService();
        await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        var sessionFile = Directory.GetFiles(Path.Combine(Workspace.Root, ".agent"), "s1.json", SearchOption.AllDirectories).Single();
        File.WriteAllText(sessionFile, "{ 这不是合法的 JSON");

        var exception = await Assert.ThrowsAsync<InvalidDataException>(() => service.GetAsync(App, "u1", "s1", CancellationToken.None));

        Assert.Contains(sessionFile, exception.Message);
    }

    [Fact]
    public async Task SessionIdsThatTryToLeaveTheDataDirectory_AreRejected()
    {
        var service = CreateService();

        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.CreateAsync(App, "u1", "../../escape", CancellationToken.None));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => service.CreateAsync(App, "..", "s1", CancellationToken.None));
    }

    [Fact]
    public async Task TimestampsAreWrittenAsIso8601()
    {
        var service = CreateService();
        var session = await service.CreateAsync(App, "u1", "s1", CancellationToken.None);
        await service.AppendEventAsync(session, Event("e1", "user", "x"), CancellationToken.None);
        var sessionFile = Directory.GetFiles(Path.Combine(Workspace.Root, ".agent"), "s1.json", SearchOption.AllDirectories).Single();

        Assert.Contains("2026-01-01T00:00:01", File.ReadAllText(sessionFile));
    }
}
