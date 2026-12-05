using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Protocol;
using Xunit;

public sealed class AnswerAttemptRecordTests
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    const string Canary = "sk-answer-canary";
    const string Message = "question-canary";
    const string FieldName = "field-canary";

    [Theory]
    [InlineData("delivered", AnswerOutcome.Delivered)]
    [InlineData("screen", AnswerOutcome.Refused)]
    [InlineData("platform", AnswerOutcome.Refused)]
    [InlineData("closed", AnswerOutcome.Stale)]
    [InlineData("unconfirmed", AnswerOutcome.Unconfirmed)]
    [InlineData("approval", AnswerOutcome.Refused)]
    public async Task Each_new_answer_attempt_writes_one_content_free_allow_listed_record(string stop, AnswerOutcome outcome)
    {
        using var f = new Fixture();
        var events = f.CopilotSession(Id, 100, name: "session-title-canary");
        var arguments = JsonSerializer.SerializeToElement(new
        {
            message = Message,
            requestedSchema = new
            {
                properties = new Dictionary<string, object>
                {
                    [FieldName] = new { type = "string", @enum = new[] { "first", Canary } },
                },
            },
        });
        Fixture.Append(events, Copilot.Event("session.start", new { copilotVersion = "1.0.121" }, 0),
            Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.ToolStart("q1", "ask_user", arguments, 3));
        if (stop == "approval")
        {
            Fixture.Append(events, Copilot.ToolDone("q1", 4), Copilot.ToolStart("c1", "powershell", new { command = Canary }, 5),
                Copilot.Permission("r1", "c1", Copilot.Prompts["commands"], 6));
        }
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new Replay(events, stop == "screen", stop != "unconfirmed");
        var logged = new List<string>();
        var service = new AnswerService(source, f.Processes, injector, injector, injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome,
            PlatformSupported = stop != "platform",
            ResumeWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1),
            FormRecheck = TimeSpan.Zero,
            ConfirmTimeout = TimeSpan.FromMilliseconds(10),
            CopilotRemoteApproval = stop != "approval",
        }, logged.Add);
        if (stop == "closed") { Fixture.Append(events, Copilot.ToolDone("q1", 4)); await source.RefreshAsync(); }
        var answer = CopilotPlannerTests.Answer(new Dictionary<string, string> { [FieldName] = Canary }) with { Id = Id, Question = "q1" };
        if (stop == "approval")
        {
            answer = answer with
            {
                Question = source.Get(Id)!.Question!.Id,
                Fields = new Dictionary<string, JsonElement> { ["decision"] = JsonSerializer.SerializeToElement("approve") }
            };
        }

        var result = await service.AnswerAsync(answer, sender: "sender-canary");
        Assert.Equal(outcome, result.Outcome);
        Assert.Equal(outcome, (await service.AnswerAsync(answer, sender: "sender-canary")).Outcome);

        var line = Assert.Single(logged, s => s.StartsWith("{\"schema\":\"delivery-record/v1\"", StringComparison.Ordinal));
        using var doc = JsonDocument.Parse(line);
        var record = doc.RootElement;
        Assert.Equal(new[] { "schema", "v", "at", "request", "session", "kind", "agent", "cliVersion", "hostVersion",
            "shape", "reads", "stages", "elapsed", "outcome", "reason", "fieldsDone" },
            record.EnumerateObject().Select(p => p.Name));
        Assert.Equal(new[] { "type", "fields", "kinds", "options" }, record.GetProperty("shape").EnumerateObject().Select(p => p.Name));
        Assert.Equal(new[] { "count", "reReads", "steady" }, record.GetProperty("reads").EnumerateObject().Select(p => p.Name));
        Assert.Equal(new[] { "received", "slot", "typed", "confirmed" }, record.GetProperty("stages").EnumerateObject().Select(p => p.Name));
        Assert.Equal(outcome.ToString().ToLowerInvariant(), record.GetProperty("outcome").GetString());
        Assert.Matches("^[0-9A-F]{64}$", record.GetProperty("session").GetString()!);
        Assert.NotEqual(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("delivery-record/v1:session\0" + Id))),
            record.GetProperty("session").GetString());
        Assert.EndsWith("Z", record.GetProperty("at").GetString());
        foreach (var text in new[] { Canary, Message, FieldName, "session-title-canary", "sender-canary", Id, f.Root })
        {
            Assert.DoesNotContain(text, line);
            Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(text)), line);
            Assert.DoesNotContain(Uri.EscapeDataString(text), line);
        }
        if (stop is "screen" or "delivered" or "unconfirmed")
        {
            Assert.Single(logged, s => s.StartsWith("answer-attempt v=1 ", StringComparison.Ordinal));
            Assert.Equal("1.0.121", record.GetProperty("cliVersion").GetString());
            Assert.Equal(1, record.GetProperty("shape").GetProperty("fields").GetInt32());
        }
        if (stop == "screen")
        {
            Assert.Equal("form.not-shown." + CopilotFormScreen.Name(FormCheck.Message), record.GetProperty("reason").GetString());
            Assert.Empty(injector.Sends);
        }
        if (stop == "delivered")
        {
            Assert.Equal(JsonValueKind.Null, record.GetProperty("reason").ValueKind);
            Assert.Equal(1, record.GetProperty("fieldsDone").GetInt32());
        }
        if (stop == "approval")
        {
            Assert.Equal("approval", record.GetProperty("shape").GetProperty("type").GetString());
            Assert.Equal("answer.refused", record.GetProperty("reason").GetString());
            Assert.Empty(injector.Sends);
        }
    }

    [Fact]
    public void Legacy_free_text_and_result_messages_cannot_enter_the_structured_record()
    {
        var trace = new CopilotAnswerTrace(TimeProvider.System, Canary, Canary);
        trace.Cli(Canary);
        trace.Stage(Canary);
        trace.Resume(Canary);
        var timeline = new DeliveryTimeline(TimeProvider.System, Canary, Guid.NewGuid(), _ => { });
        foreach (var check in Enum.GetValues<FormCheck>())
        {
            trace.Failed(check, 12);
            var line = trace.Record(Guid.NewGuid(), null, timeline, new AnswerResult(AnswerOutcome.Refused, Canary));
            Assert.DoesNotContain(Canary, line);
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("form.not-shown." + CopilotFormScreen.Name(check), doc.RootElement.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("session").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("cliVersion").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("stages").GetProperty("confirmed").ValueKind);
        }
        using var delivered = JsonDocument.Parse(trace.Record(Guid.NewGuid(), null, timeline, new AnswerResult(AnswerOutcome.Delivered)));
        Assert.Equal(JsonValueKind.Null, delivered.RootElement.GetProperty("reason").ValueKind);
    }

    sealed class Replay(string events, bool wrongMessage, bool record) : IConsoleInjector, IAgentHaBridgeProbe, ITargetGuard
    {
        public readonly List<KeySend> Sends = [];
        bool moved, entered;
        public string? Active() => null;
        public string? Refuse(int processId) => null;
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var rule = new string('\u2500', 80);
            List<string> rows = [rule, " Copilot needs information.", "", " " + (wrongMessage ? "another-question" : Message), "",
                " " + FieldName + ":", (moved ? "   " : " \u276F ") + "first", (moved ? " \u276F " : "   ") + Canary,
                "", " enter accept \u00B7 ctrl+d decline \u00B7 esc cancel", rule];
            return Task.FromResult(new ConsoleScreen(entered ? ["(sent)"] : rows, null));
        }
        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Assert.Null(plan.Proceed?.Invoke());
            var rows = (await ReadScreenAsync(processId, cancellationToken)).Rows!;
            foreach (var send in plan.Sends)
            {
                Assert.All(send.Expect!, row => Assert.Equal(rows[row.Row], row.Text));
                Sends.Add(send);
                if (send.Text.Contains(KeyPlan.Down, StringComparison.Ordinal)) { moved = true; }
                if (send.Enter) { entered = true; }
            }
            if (entered && record)
            {
                Fixture.Append(events, Copilot.Event("human_response.recorded", new
                {
                    toolCallId = "q1",
                    response = new { content = new Dictionary<string, string> { [FieldName] = Canary } },
                }, 5));
            }
            return new InjectionResult(InjectionStatus.Typed, Canary);
        }
    }
}
