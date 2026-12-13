using AgentDemo.Core.A2a;
using AgentDemo.Tests.TestSupport;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-24")]
[Trait("Card", "L-69")]
public class AC24_A2aTaskStoreTests
{
    private readonly ManualTimeProvider _clock = new();
    private readonly A2aTaskStore _store;

    public AC24_A2aTaskStoreTests()
    {
        _store = new A2aTaskStore(_clock);
    }

    private static A2aMessage Message(string text, string? contextId = null, A2aRole role = A2aRole.User) => new()
    {
        MessageId = "m-" + text,
        ContextId = contextId,
        Role = role,
        Parts = [A2aPart.FromText(text)]
    };

    private A2aTask CreateTask(string text = "hello", string? contextId = null) => _store.Create(Message(text, contextId));

    [Fact]
    public void Create_MakesASubmittedTask_WithTheMessageInItsHistory()
    {
        var task = CreateTask("hello", "ctx-1");

        Assert.Equal(32, task.Id.Length);
        Assert.Equal("ctx-1", task.ContextId);
        Assert.Equal(A2aTaskState.Submitted, task.Status.State);
        Assert.Equal(_clock.GetUtcNow(), task.Status.Timestamp);
        var entry = Assert.Single(task.History!);
        Assert.Equal((task.Id, "ctx-1"), (entry.TaskId, entry.ContextId));
        Assert.Equal("hello", entry.Parts[0].Text);
    }

    [Fact]
    public void Create_WithoutAContext_MakesANewOne_AndTwoTasksGetDifferentIds()
    {
        var first = CreateTask();
        var second = CreateTask();

        Assert.Equal(32, first.ContextId.Length);
        Assert.NotEqual(first.Id, second.Id);
        Assert.NotEqual(first.ContextId, second.ContextId);
    }

    [Fact]
    public void Create_DoesNotChangeTheCallersMessage()
    {
        var message = Message("hello");

        _store.Create(message);

        Assert.Null(message.TaskId);
        Assert.Null(message.ContextId);
    }

    [Fact]
    public void TheReturnedTask_IsACopy()
    {
        var task = CreateTask();
        task.Status.State = A2aTaskState.Completed;
        task.History!.Clear();

        var stored = _store.TryGet(task.Id, null)!;

        Assert.Equal(A2aTaskState.Submitted, stored.Status.State);
        Assert.Single(stored.History!);
    }

    [Fact]
    public void TryGet_UnknownId_IsNull()
    {
        Assert.Null(_store.TryGet("nope", null));
    }

    [Fact]
    public void Transition_FollowsTheLegalMoves_AndSetsTheMessageAndTime()
    {
        var task = CreateTask();
        _clock.Advance(TimeSpan.FromMinutes(1));

        var working = _store.Transition(task.Id, A2aTaskState.Working, null);
        _clock.Advance(TimeSpan.FromMinutes(1));
        var done = _store.Transition(task.Id, A2aTaskState.Completed, Message("fertig", role: A2aRole.Agent));

        Assert.Equal(A2aTaskState.Working, working.Status.State);
        Assert.Equal(task.Status.Timestamp!.Value.AddMinutes(1), working.Status.Timestamp);
        Assert.Equal(A2aTaskState.Completed, done.Status.State);
        Assert.Equal("fertig", done.Status.Message!.Parts[0].Text);
        Assert.Equal(task.Status.Timestamp.Value.AddMinutes(2), done.Status.Timestamp);
    }

    [Theory]
    [InlineData(A2aTaskState.Submitted, A2aTaskState.Working, true)]
    [InlineData(A2aTaskState.Submitted, A2aTaskState.Canceled, true)]
    [InlineData(A2aTaskState.Submitted, A2aTaskState.Rejected, true)]
    [InlineData(A2aTaskState.Submitted, A2aTaskState.Failed, true)]
    [InlineData(A2aTaskState.Submitted, A2aTaskState.Completed, false)]
    [InlineData(A2aTaskState.Submitted, A2aTaskState.InputRequired, false)]
    [InlineData(A2aTaskState.Working, A2aTaskState.Completed, true)]
    [InlineData(A2aTaskState.Working, A2aTaskState.Failed, true)]
    [InlineData(A2aTaskState.Working, A2aTaskState.Canceled, true)]
    [InlineData(A2aTaskState.Working, A2aTaskState.InputRequired, true)]
    [InlineData(A2aTaskState.Working, A2aTaskState.AuthRequired, true)]
    [InlineData(A2aTaskState.Working, A2aTaskState.Submitted, false)]
    [InlineData(A2aTaskState.Working, A2aTaskState.Rejected, false)]
    [InlineData(A2aTaskState.InputRequired, A2aTaskState.Working, true)]
    [InlineData(A2aTaskState.InputRequired, A2aTaskState.Canceled, true)]
    [InlineData(A2aTaskState.InputRequired, A2aTaskState.Failed, true)]
    [InlineData(A2aTaskState.InputRequired, A2aTaskState.Completed, false)]
    [InlineData(A2aTaskState.AuthRequired, A2aTaskState.Working, true)]
    [InlineData(A2aTaskState.AuthRequired, A2aTaskState.Completed, false)]
    public void Transition_AllowsOnlyTheLegalMoves(A2aTaskState from, A2aTaskState to, bool allowed)
    {
        var task = GetTaskInState(from);

        if (allowed)
        {
            Assert.Equal(to, _store.Transition(task.Id, to, null).Status.State);
        }
        else
        {
            var error = Assert.Throws<InvalidOperationException>(() => _store.Transition(task.Id, to, null));
            Assert.Contains(from.ToString(), error.Message);
            Assert.Contains(to.ToString(), error.Message);
            Assert.Equal(from, _store.TryGet(task.Id, null)!.Status.State);
        }
    }

    private A2aTask GetTaskInState(A2aTaskState state)
    {
        var task = CreateTask();
        switch (state)
        {
            case A2aTaskState.Submitted:
                break;
            case A2aTaskState.Working:
                _store.Transition(task.Id, A2aTaskState.Working, null);
                break;
            case A2aTaskState.InputRequired:
            case A2aTaskState.AuthRequired:
                _store.Transition(task.Id, A2aTaskState.Working, null);
                _store.Transition(task.Id, state, null);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(state));
        }

        return task;
    }

    [Theory]
    [InlineData(A2aTaskState.Completed)]
    [InlineData(A2aTaskState.Failed)]
    [InlineData(A2aTaskState.Canceled)]
    public void ATerminalTask_CannotMoveAgain(A2aTaskState terminal)
    {
        var task = CreateTask();
        _store.Transition(task.Id, A2aTaskState.Working, null);
        _store.Transition(task.Id, terminal, null);

        Assert.Throws<InvalidOperationException>(() => _store.Transition(task.Id, A2aTaskState.Working, null));
    }

    [Fact]
    public void UnknownIds_AreTaskNotFound_EverywhereTheyAreUsed()
    {
        Assert.Equal(-32001, Assert.Throws<A2aException>(() => _store.Transition("x", A2aTaskState.Working, null)).Code);
        Assert.Equal(-32001, Assert.Throws<A2aException>(() => _store.AddArtifact("x", new Artifact())).Code);
        Assert.Equal(-32001, Assert.Throws<A2aException>(() => _store.AppendHistory("x", Message("a"))).Code);
    }

    [Fact]
    public void AddArtifact_AppendsInOrder()
    {
        var task = CreateTask();

        _store.AddArtifact(task.Id, new Artifact { ArtifactId = "a1", Parts = [A2aPart.FromText("one")] });
        _store.AddArtifact(task.Id, new Artifact { ArtifactId = "a2", Parts = [A2aPart.FromText("two")] });

        var artifacts = _store.TryGet(task.Id, null)!.Artifacts!;
        Assert.Equal(new[] { "a1", "a2" }, artifacts.Select(artifact => artifact.ArtifactId).ToArray());
    }

    [Fact]
    public void AppendHistory_AddsACopyWithTheTaskAndContextIds()
    {
        var task = CreateTask("first", "ctx-9");
        var reply = Message("second", role: A2aRole.Agent);

        _store.AppendHistory(task.Id, reply);

        var history = _store.TryGet(task.Id, null)!.History!;
        Assert.Equal(2, history.Count);
        Assert.Equal((task.Id, "ctx-9"), (history[1].TaskId, history[1].ContextId));
        Assert.Null(reply.TaskId);
    }

    [Fact]
    public void AppendHistory_ToATerminalTask_IsUnsupportedOperation()
    {
        var task = CreateTask();
        _store.Transition(task.Id, A2aTaskState.Failed, null);

        var error = Assert.Throws<A2aException>(() => _store.AppendHistory(task.Id, Message("late")));

        Assert.Equal(-32004, error.Code);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData(0, -1)]
    [InlineData(2, 2)]
    [InlineData(10, 4)]
    public void HistoryLength_LimitsTheHistoryToTheLastMessages(int? length, int expectedCount)
    {
        var task = CreateTask("m1");
        foreach (var text in new[] { "m2", "m3", "m4" })
        {
            _store.AppendHistory(task.Id, Message(text));
        }

        var history = _store.TryGet(task.Id, length)!.History;

        if (expectedCount < 0)
        {
            Assert.Null(history);
        }
        else
        {
            Assert.Equal(expectedCount, history!.Count);
            Assert.Equal("m4", history[^1].Parts[0].Text);
        }
    }

    [Fact]
    public void ANegativeHistoryLength_Throws()
    {
        var task = CreateTask();

        Assert.Throws<ArgumentOutOfRangeException>(() => _store.TryGet(task.Id, -1));
    }

    [Fact]
    public void TryCancel_CancelsALiveTask()
    {
        var task = CreateTask();

        var cancelled = _store.TryCancel(task.Id, out var result, out var code);

        Assert.True(cancelled);
        Assert.Equal(0, code);
        Assert.Equal(A2aTaskState.Canceled, result!.Status.State);
        Assert.Equal(A2aTaskState.Canceled, _store.TryGet(task.Id, null)!.Status.State);
    }

    [Fact]
    public void TryCancel_ATerminalTask_IsNotCancelable_AndUnchanged()
    {
        var task = CreateTask();
        _store.Transition(task.Id, A2aTaskState.Working, null);
        _store.Transition(task.Id, A2aTaskState.Completed, null);

        var cancelled = _store.TryCancel(task.Id, out var result, out var code);

        Assert.False(cancelled);
        Assert.Equal(-32002, code);
        Assert.Equal(A2aTaskState.Completed, result!.Status.State);
    }

    [Fact]
    public void TryCancel_UnknownId_IsTaskNotFound()
    {
        var cancelled = _store.TryCancel("nope", out var result, out var code);

        Assert.False(cancelled);
        Assert.Null(result);
        Assert.Equal(-32001, code);
    }

    [Fact]
    public void BadArguments_Throw()
    {
        Assert.Throws<ArgumentNullException>(() => new A2aTaskStore(null!));
        Assert.Throws<ArgumentNullException>(() => _store.Create(null!));
    }
}

[Trait("AC", "AC-24")]
[Trait("Card", "L-69b")]
public class AC24_A2aTaskStoreListTests
{
    private readonly ManualTimeProvider _clock = new();
    private readonly A2aTaskStore _store;

    public AC24_A2aTaskStoreListTests()
    {
        _store = new A2aTaskStore(_clock);
    }

    private static A2aMessage Message(string text, string? contextId = null, A2aRole role = A2aRole.User) => new()
    {
        MessageId = "m-" + text,
        ContextId = contextId,
        Role = role,
        Parts = [A2aPart.FromText(text)]
    };

    private A2aTask CreateTask(string text = "hello", string? contextId = null) => _store.Create(Message(text, contextId));

    private List<A2aTask> CreateTasks(int count, string? contextId = null)
    {
        var tasks = new List<A2aTask>();
        for (var index = 0; index < count; index++)
        {
            tasks.Add(CreateTask("task " + index, contextId));
            _clock.Advance(TimeSpan.FromSeconds(1));
        }

        return tasks;
    }

    [Fact]
    public void List_NewestStatusFirst_WithTheDefaultPage()
    {
        var tasks = CreateTasks(3);

        var response = _store.List(new ListTasksRequest());

        Assert.Equal(tasks.AsEnumerable().Reverse().Select(task => task.Id).ToArray(), response.Tasks.Select(task => task.Id).ToArray());
        Assert.Equal((50, 3, ""), (response.PageSize, response.TotalSize, response.NextPageToken));
    }

    [Fact]
    public void List_Pages_AreLinkedByTheirTokens_AndTheLastPageHasAnEmptyToken()
    {
        var tasks = CreateTasks(5);
        var expected = tasks.AsEnumerable().Reverse().Select(task => task.Id).ToArray();

        var first = _store.List(new ListTasksRequest { PageSize = 2 });
        var second = _store.List(new ListTasksRequest { PageSize = 2, PageToken = first.NextPageToken });
        var third = _store.List(new ListTasksRequest { PageSize = 2, PageToken = second.NextPageToken });

        Assert.Equal(expected[..2], first.Tasks.Select(task => task.Id).ToArray());
        Assert.NotEqual("", first.NextPageToken);
        Assert.Equal(expected[2..4], second.Tasks.Select(task => task.Id).ToArray());
        Assert.Equal(expected[4..], third.Tasks.Select(task => task.Id).ToArray());
        Assert.Equal("", third.NextPageToken);
        Assert.Equal(5, third.TotalSize);
        Assert.Equal(2, third.PageSize);
    }

    [Fact]
    public void List_ATaskWhoseStatusChangesWhilePaging_DoesNotShiftTheNextPage()
    {
        var tasks = CreateTasks(5);
        var expected = tasks.AsEnumerable().Reverse().Select(task => task.Id).ToArray();
        var first = _store.List(new ListTasksRequest { PageSize = 2 });

        // The last task of the first page changes status and moves to the front; the second page must still start after it.
        _clock.Advance(TimeSpan.FromSeconds(1));
        _store.Transition(expected[1], A2aTaskState.Working, null);
        var second = _store.List(new ListTasksRequest { PageSize = 2, PageToken = first.NextPageToken });

        Assert.Equal(expected[2..4], second.Tasks.Select(task => task.Id).ToArray());
    }

    [Fact]
    public void List_AnUnknownPageToken_IsRejected()
    {
        CreateTasks(1);

        Assert.ThrowsAny<ArgumentException>(() => _store.List(new ListTasksRequest { PageToken = "not-a-token" }));
    }

    [Fact]
    public void TheStore_ForgetsTheOldestFinishedTasks_BeyondItsLimit()
    {
        var first = CreateTask("first");
        _store.Transition(first.Id, A2aTaskState.Working, null);
        _store.Transition(first.Id, A2aTaskState.Completed, null);
        var running = CreateTask("running");
        for (var index = 0; index < A2aTaskStore.MaximumStoredTasks - 1; index++)
        {
            CreateTask("filler");
        }

        Assert.Null(_store.TryGet(first.Id, null));
        Assert.NotNull(_store.TryGet(running.Id, null));
    }

    [Fact]
    public void List_ExactlyOneFullPage_HasNoNextPage()
    {
        CreateTasks(2);

        var response = _store.List(new ListTasksRequest { PageSize = 2 });

        Assert.Equal("", response.NextPageToken);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(101)]
    [InlineData(-5)]
    public void List_APageSizeOutsideOneToHundred_Throws(int pageSize)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _store.List(new ListTasksRequest { PageSize = pageSize }));
    }

    [Fact]
    public void List_AnUnknownPageToken_Throws()
    {
        CreateTasks(1);

        Assert.Throws<ArgumentException>(() => _store.List(new ListTasksRequest { PageToken = "nope" }));
    }

    [Fact]
    public void List_Filters_ByContextStatusAndTime_AndTotalSizeCountsTheMatches()
    {
        var a = CreateTasks(3, "ctx-a");
        CreateTasks(2, "ctx-b");
        _store.Transition(a[0].Id, A2aTaskState.Working, null);

        var byContext = _store.List(new ListTasksRequest { ContextId = "ctx-a", PageSize = 1 });
        var byStatus = _store.List(new ListTasksRequest { Status = A2aTaskState.Working });
        var byTime = _store.List(new ListTasksRequest { StatusTimestampAfter = a[2].Status.Timestamp });

        Assert.Equal(3, byContext.TotalSize);
        Assert.Single(byContext.Tasks);
        Assert.Equal(new[] { a[0].Id }, byStatus.Tasks.Select(task => task.Id).ToArray());
        Assert.Equal(4, byTime.TotalSize);
        Assert.DoesNotContain(byTime.Tasks, task => task.Id == a[1].Id);
    }

    [Fact]
    public void List_ArtifactsAreLeftOut_UnlessAsked()
    {
        var task = CreateTask();
        _store.AddArtifact(task.Id, new Artifact { ArtifactId = "a1", Parts = [A2aPart.FromText("x")] });

        var without = _store.List(new ListTasksRequest());
        var with = _store.List(new ListTasksRequest { IncludeArtifacts = true });

        Assert.Null(without.Tasks[0].Artifacts);
        Assert.Single(with.Tasks[0].Artifacts!);
    }

    [Fact]
    public void List_HistoryLength_AppliesToEveryTask()
    {
        var task = CreateTask("m1");
        _store.AppendHistory(task.Id, Message("m2"));

        var response = _store.List(new ListTasksRequest { HistoryLength = 1 });

        Assert.Single(response.Tasks[0].History!);
    }

    [Fact]
    public async Task ParallelCreates_AreAllStored()
    {
        await Task.WhenAll(Enumerable.Range(0, 100).Select(index => Task.Run(() => _store.Create(Message("t" + index)))));

        Assert.Equal(100, _store.List(new ListTasksRequest { PageSize = 100 }).TotalSize);
    }
}

[Trait("AC", "AC-24")]
[Trait("Card", "L-70")]
public class AC24_AgentCardBuilderTests
{
    private static readonly IReadOnlyList<AgentDemo.Core.Tools.IAgentTool> Tools =
        AgentDemo.Core.Tools.DefaultTools.CreateRegistry().Subset(["calculator", "list_dir"]).All;

    private static AgentCard Build(string apiKey = "", string baseUrl = "http://localhost:8765", string description = "") =>
        AgentCardBuilder.Build(
            new AgentDemo.Core.Configuration.A2aOptions { ApiKey = apiKey, Description = description },
            baseUrl,
            Tools,
            "1.2.3");

    [Fact]
    public void TheFixedFields()
    {
        var card = Build();

        Assert.Equal("AgentDemo", card.Name);
        Assert.Equal("1.2.3", card.Version);
        Assert.Equal(new[] { "text/plain" }, card.DefaultInputModes.ToArray());
        Assert.Equal(new[] { "text/plain" }, card.DefaultOutputModes.ToArray());
        Assert.False(card.Capabilities.Streaming);
        Assert.False(card.Capabilities.PushNotifications);
        var face = Assert.Single(card.SupportedInterfaces);
        Assert.Equal(("http://localhost:8765/a2a", "JSONRPC", "1.0"), (face.Url, face.ProtocolBinding, face.ProtocolVersion));
    }

    [Theory]
    [InlineData("http://localhost:8765/")]
    [InlineData("http://localhost:8765///")]
    [InlineData("http://localhost:8765")]
    public void TrailingSlashes_OfTheBaseUrl_AreIgnored(string baseUrl)
    {
        Assert.Equal("http://localhost:8765/a2a", Build(baseUrl: baseUrl).SupportedInterfaces[0].Url);
    }

    [Fact]
    public void TheDescription_ComesFromTheOptions_OrTheDefaultWhenBlank()
    {
        Assert.Equal("我的智能体", Build(description: "我的智能体").Description);
        Assert.Equal("按《智能体设计模式》实现的本地编码智能体", Build(description: "  ").Description);
    }

    [Fact]
    public void Skills_GeneralFirst_ThenOnePerExposedTool()
    {
        var card = Build();

        Assert.Equal(new[] { "general", "calculator", "list_dir" }, card.Skills.Select(skill => skill.Id).ToArray());
        Assert.Equal("通用任务", card.Skills[0].Name);
        Assert.Equal(new[] { "general" }, card.Skills[0].Tags.ToArray());
        Assert.Equal("calculator", card.Skills[1].Name);
        Assert.Equal(Tools[0].Description, card.Skills[1].Description);
        Assert.Equal(new[] { "readonly" }, card.Skills[1].Tags.ToArray());
    }

    [Fact]
    public void WithoutAnApiKey_ThereIsNoSecurity()
    {
        var card = Build();

        Assert.Null(card.SecuritySchemes);
        Assert.Null(card.SecurityRequirements);
    }

    [Fact]
    public void WithAnApiKey_TheSchemeAndTheRequirementAreDeclared()
    {
        var card = Build(apiKey: "secret");

        Assert.Equal(
            """{"apiKeySecurityScheme":{"location":"header","name":"X-API-Key"}}""",
            card.SecuritySchemes!["apiKey"].ToJsonString());
        Assert.Equal("""[{"schemes":{"apiKey":{"list":[]}}}]""", card.SecurityRequirements!.ToJsonString());
        Assert.DoesNotContain("secret", System.Text.Json.JsonSerializer.Serialize(card));
    }

    [Fact]
    public void BadArguments_Throw()
    {
        var options = new AgentDemo.Core.Configuration.A2aOptions();

        Assert.Throws<ArgumentNullException>(() => AgentCardBuilder.Build(null!, "http://x", Tools, "1"));
        Assert.Throws<ArgumentNullException>(() => AgentCardBuilder.Build(options, "http://x", null!, "1"));
        Assert.Throws<ArgumentException>(() => AgentCardBuilder.Build(options, " ", Tools, "1"));
    }

}
