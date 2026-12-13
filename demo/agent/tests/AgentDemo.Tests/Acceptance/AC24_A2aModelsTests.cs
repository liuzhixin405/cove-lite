using System.Text.Json;
using System.Text.Json.Nodes;
using AgentDemo.Core.A2a;

namespace AgentDemo.Tests.Acceptance;

[Trait("AC", "AC-24")]
[Trait("Card", "L-68")]
public class AC24_A2aModelsTests
{
    private static readonly (A2aTaskState State, string Text)[] States =
    [
        (A2aTaskState.Unspecified, "TASK_STATE_UNSPECIFIED"),
        (A2aTaskState.Submitted, "TASK_STATE_SUBMITTED"),
        (A2aTaskState.Working, "TASK_STATE_WORKING"),
        (A2aTaskState.Completed, "TASK_STATE_COMPLETED"),
        (A2aTaskState.Failed, "TASK_STATE_FAILED"),
        (A2aTaskState.Canceled, "TASK_STATE_CANCELED"),
        (A2aTaskState.InputRequired, "TASK_STATE_INPUT_REQUIRED"),
        (A2aTaskState.Rejected, "TASK_STATE_REJECTED"),
        (A2aTaskState.AuthRequired, "TASK_STATE_AUTH_REQUIRED")
    ];

    public static TheoryData<A2aTaskState, string> StateCases()
    {
        var data = new TheoryData<A2aTaskState, string>();
        foreach (var (state, text) in States)
        {
            data.Add(state, text);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StateCases))]
    public void EveryTaskState_IsWrittenAndReadAsItsProtocolText(A2aTaskState state, string text)
    {
        Assert.Equal($"\"{text}\"", JsonSerializer.Serialize(state));
        Assert.Equal(state, JsonSerializer.Deserialize<A2aTaskState>($"\"{text}\""));
    }

    [Theory]
    [InlineData("\"TASK_STATE_UNKNOWN\"")]
    [InlineData("\"completed\"")]
    [InlineData("\"task_state_completed\"")]
    [InlineData("3")]
    [InlineData("null")]
    public void ATaskStateThatIsNotKnown_ThrowsJsonException_NamingTheText(string json)
    {
        var error = Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<A2aTaskState>(json));

        if (json.StartsWith('"'))
        {
            Assert.Contains(json.Trim('"'), error.Message);
        }
    }

    [Fact]
    public void ATaskStateOutsideTheEnum_CannotBeWritten()
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Serialize((A2aTaskState)99));
    }

    [Theory]
    [InlineData(A2aRole.Unspecified, "ROLE_UNSPECIFIED")]
    [InlineData(A2aRole.User, "ROLE_USER")]
    [InlineData(A2aRole.Agent, "ROLE_AGENT")]
    public void EveryRole_IsWrittenAndReadAsItsProtocolText(A2aRole role, string text)
    {
        Assert.Equal($"\"{text}\"", JsonSerializer.Serialize(role));
        Assert.Equal(role, JsonSerializer.Deserialize<A2aRole>($"\"{text}\""));
    }

    [Theory]
    [InlineData("\"ROLE_ROBOT\"")]
    [InlineData("\"user\"")]
    [InlineData("1")]
    public void ARoleThatIsNotKnown_ThrowsJsonException(string json)
    {
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<A2aRole>(json));
    }

    [Theory]
    [InlineData(A2aTaskState.Completed, true, false)]
    [InlineData(A2aTaskState.Failed, true, false)]
    [InlineData(A2aTaskState.Canceled, true, false)]
    [InlineData(A2aTaskState.Rejected, true, false)]
    [InlineData(A2aTaskState.InputRequired, false, true)]
    [InlineData(A2aTaskState.AuthRequired, false, true)]
    [InlineData(A2aTaskState.Working, false, false)]
    [InlineData(A2aTaskState.Submitted, false, false)]
    [InlineData(A2aTaskState.Unspecified, false, false)]
    public void TerminalAndInterruptedStates(A2aTaskState state, bool terminal, bool interrupted)
    {
        Assert.Equal(terminal, A2aTaskStates.IsTerminal(state));
        Assert.Equal(interrupted, A2aTaskStates.IsInterrupted(state));
    }

    [Fact]
    public void FromText_MakesAPartWithOnlyText()
    {
        var part = A2aPart.FromText("你好");

        Assert.Equal("你好", part.Text);
        Assert.Null(part.Raw);
        Assert.Null(part.Url);
        Assert.Null(part.Data);
        Assert.Null(part.Validate());
    }

    [Theory]
    [InlineData("""{"text":"a"}""", null)]
    [InlineData("""{"raw":"AAEC"}""", null)]
    [InlineData("""{"url":"https://example.com/a.png"}""", null)]
    [InlineData("""{"data":{"k":1}}""", null)]
    [InlineData("""{"text":""}""", null)]
    [InlineData("""{"text":"a","url":"b"}""", "Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 2 个")]
    [InlineData("""{"text":"a","raw":"b","data":[1]}""", "Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 3 个")]
    [InlineData("""{}""", "Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 0 个")]
    [InlineData("""{"filename":"a.txt","mediaType":"text/plain"}""", "Part 必须且只能包含 text、raw、url、data 其中之一，实际包含 0 个")]
    public void PartValidate_RequiresExactlyOneContent(string json, string? expected)
    {
        var part = JsonSerializer.Deserialize<A2aPart>(json)!;

        Assert.Equal(expected, part.Validate());
    }

    [Fact]
    public void SendMessageResponseValidate_RequiresExactlyOne()
    {
        var task = new A2aTask { Id = "t" };
        var message = new A2aMessage { MessageId = "m" };

        Assert.Null(new SendMessageResponse { Task = task }.Validate());
        Assert.Null(new SendMessageResponse { Message = message }.Validate());
        Assert.NotNull(new SendMessageResponse().Validate());
        Assert.NotNull(new SendMessageResponse { Task = task, Message = message }.Validate());
    }

    [Fact]
    public void ATask_RoundTrips_AndNullFieldsAreLeftOut()
    {
        const string Json = """
            {"id":"t1","contextId":"c1","status":{"state":"TASK_STATE_COMPLETED","timestamp":"2026-12-12T10:00:00+00:00",
             "message":{"messageId":"m2","role":"ROLE_AGENT","parts":[{"text":"done"}]}},
             "artifacts":[{"artifactId":"a1","name":"result","parts":[{"text":"HELLO"}]}],
             "history":[{"messageId":"m1","contextId":"c1","taskId":"t1","role":"ROLE_USER","parts":[{"text":"hello"}]}]}
            """;

        var task = JsonSerializer.Deserialize<A2aTask>(Json)!;
        var again = JsonNode.Parse(JsonSerializer.Serialize(task))!;

        Assert.Equal(A2aTaskState.Completed, task.Status.State);
        Assert.Equal("HELLO", task.Artifacts![0].Parts[0].Text);
        Assert.Equal(A2aRole.User, task.History![0].Role);
        Assert.Equal("TASK_STATE_COMPLETED", again["status"]!["state"]!.GetValue<string>());
        Assert.Equal("ROLE_AGENT", again["status"]!["message"]!["role"]!.GetValue<string>());
        Assert.Null(again["metadata"]);
        Assert.Null(again["artifacts"]![0]!["description"]);
        Assert.Null(again["history"]![0]!["parts"]![0]!["raw"]);
    }

    [Fact]
    public void AnAgentCard_RoundTrips_WithTheSecurityScheme()
    {
        const string Json = """
            {"name":"AgentDemo","description":"d","supportedInterfaces":[{"url":"http://localhost:8765/a2a","protocolBinding":"JSONRPC","protocolVersion":"1.0"}],
             "version":"1.0","capabilities":{"streaming":false,"pushNotifications":false},
             "securitySchemes":{"apiKey":{"apiKeySecurityScheme":{"location":"header","name":"X-API-Key"}}},
             "securityRequirements":[{"schemes":{"apiKey":{"list":[]}}}],
             "defaultInputModes":["text/plain"],"defaultOutputModes":["text/plain"],
             "skills":[{"id":"general","name":"通用任务","description":"x","tags":["general"]}]}
            """;

        var card = JsonSerializer.Deserialize<AgentCard>(Json)!;
        var again = JsonNode.Parse(JsonSerializer.Serialize(card))!;

        Assert.Equal("JSONRPC", card.SupportedInterfaces[0].ProtocolBinding);
        Assert.Equal("X-API-Key", card.SecuritySchemes!["apiKey"]["apiKeySecurityScheme"]!["name"]!.GetValue<string>());
        Assert.False(again["capabilities"]!["streaming"]!.GetValue<bool>());
        Assert.Null(again["provider"]);
        Assert.Null(again["signatures"]);
        Assert.Equal("[]", again["securityRequirements"]![0]!["schemes"]!["apiKey"]!["list"]!.ToJsonString());
    }

    [Fact]
    public void AListTasksResponse_AlwaysWritesItsFourFields()
    {
        var json = JsonNode.Parse(JsonSerializer.Serialize(new ListTasksResponse()))!;

        Assert.Equal("", json["nextPageToken"]!.GetValue<string>());
        Assert.Equal(0, json["pageSize"]!.GetValue<int>());
        Assert.Equal(0, json["totalSize"]!.GetValue<int>());
        Assert.Empty(json["tasks"]!.AsArray());
    }

    [Fact]
    public void ASendMessageRequest_ReadsTheConfiguration()
    {
        var request = JsonSerializer.Deserialize<SendMessageRequest>("""
            {"message":{"messageId":"m1","role":"ROLE_USER","parts":[{"text":"hi"}]},"configuration":{"returnImmediately":true,"historyLength":2}}
            """)!;

        Assert.True(request.Configuration!.ReturnImmediately);
        Assert.Equal(2, request.Configuration.HistoryLength);
        Assert.Equal("hi", request.Message.Parts[0].Text);
    }

    [Fact]
    public void TheCodesAndNames_AreTheProtocolOnes()
    {
        Assert.Equal(-32001, A2aErrorCodes.TaskNotFound);
        Assert.Equal(-32002, A2aErrorCodes.TaskNotCancelable);
        Assert.Equal(-32004, A2aErrorCodes.UnsupportedOperation);
        Assert.Equal(-32009, A2aErrorCodes.VersionNotSupported);
        Assert.Equal(-32601, A2aErrorCodes.MethodNotFound);
        Assert.Equal("A2A-Version", A2aHeaders.Version);
        Assert.Equal("1.0", A2aProtocol.Version);
        Assert.Equal("/.well-known/agent-card.json", A2aProtocol.WellKnownCardPath);
        Assert.Equal("SendMessage", A2aMethods.SendMessage);
        Assert.Equal(-32001, new A2aException(-32001, "x").Code);
    }
}
