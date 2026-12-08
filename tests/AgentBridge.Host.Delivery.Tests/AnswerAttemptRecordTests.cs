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
    [InlineData("another", AnswerOutcome.Stale)]
    [InlineData("unconfirmed", AnswerOutcome.Unconfirmed)]
    [InlineData("approval", AnswerOutcome.Refused)]
    [InlineData("approval-screen", AnswerOutcome.Refused)]
    [InlineData("record-log-fails", AnswerOutcome.Delivered)]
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
        var approval = stop.StartsWith("approval", StringComparison.Ordinal);
        if (approval)
        {
            Fixture.Append(events, Copilot.ToolDone("q1", 4), Copilot.ToolStart("c1", "powershell", new { command = Canary }, 5),
                Copilot.Permission("r1", "c1", Copilot.Prompts["commands"], 6));
        }
        f.Processes.Run(AgentKind.Copilot, 100);
        await using var source = f.Source();
        await source.RefreshAsync();
        var injector = new Replay(events, stop == "screen", stop != "unconfirmed");
        var logged = new List<string>();
        // A record that cannot be written must not turn an answer already typed into a failure.
        void Log(string s)
        {
            logged.Add(s);
            if (stop == "record-log-fails" && s.StartsWith("{\"schema\":\"delivery-record/v1\"", StringComparison.Ordinal)) { throw new IOException("log"); }
        }
        var service = new AnswerService(source, f.Processes, injector, injector, injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome,
            PlatformSupported = stop != "platform",
            ResumeWait = TimeSpan.Zero,
            PollInterval = TimeSpan.FromMilliseconds(1),
            FormRecheck = TimeSpan.Zero,
            ConfirmTimeout = TimeSpan.FromMilliseconds(10),
            CopilotRemoteApproval = stop != "approval",
            HostVersion = "0.1.7",
        }, Log);
        if (stop == "closed") { Fixture.Append(events, Copilot.ToolDone("q1", 4)); await source.RefreshAsync(); }
        var answer = CopilotPlannerTests.Answer(new Dictionary<string, string> { [FieldName] = Canary }) with { Id = Id, Question = stop == "another" ? "q0" : "q1" };
        if (approval)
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
        // The host's own version, never the delivery library's (1.0.0.0 in every build).
        Assert.Equal("0.1.7", record.GetProperty("hostVersion").GetString());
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
        if (stop == "another")
        {
            // A stale answer never takes the shape of the question the session has opened since.
            Assert.Equal("copilot", record.GetProperty("agent").GetString());
            Assert.Equal("unknown", record.GetProperty("shape").GetProperty("type").GetString());
            Assert.Equal(0, record.GetProperty("shape").GetProperty("fields").GetInt32());
            Assert.Equal(0, record.GetProperty("shape").GetProperty("kinds").GetArrayLength());
        }
        if (stop == "delivered")
        {
            Assert.Equal(JsonValueKind.Null, record.GetProperty("reason").ValueKind);
            Assert.Equal(1, record.GetProperty("fieldsDone").GetInt32());
        }
        if (approval)
        {
            Assert.Equal("approval", record.GetProperty("shape").GetProperty("type").GetString());
            Assert.Equal("answer.refused", record.GetProperty("reason").GetString());
            Assert.Empty(injector.Sends);
            // An approval that reached the screen and found it not matching read it once.
            Assert.Equal(stop == "approval-screen" ? 1 : 0, record.GetProperty("reads").GetProperty("count").GetInt32());
        }
    }

    // A Codex approval is never confirmed and a Claude answer can time out, both fully typed;
    // only a Copilot form counts its fields as they go (Taken), which may stop partway.
    [Theory]
    [InlineData(AgentKind.Codex, QuestionKind.Approval, 1)]
    [InlineData(AgentKind.Claude, QuestionKind.Form, 1)]
    [InlineData(AgentKind.Copilot, QuestionKind.Approval, 1)]
    [InlineData(AgentKind.Copilot, QuestionKind.Form, 0)]
    public void A_fully_typed_unconfirmed_answer_counts_its_fields_done_unless_a_Copilot_form_counted_them(AgentKind agent, QuestionKind kind, int done)
    {
        var trace = Observed(agent, kind, 1);
        var timeline = new DeliveryTimeline(TimeProvider.System, "answer", Guid.NewGuid(), _ => { });
        Assert.Equal(0, Read(trace, timeline, AnswerOutcome.Unconfirmed).GetProperty("fieldsDone").GetInt32());
        timeline.Typed(false);
        Assert.Equal(done, Read(trace, timeline, AnswerOutcome.Unconfirmed).GetProperty("fieldsDone").GetInt32());
    }

    // The person may finish a part-typed Copilot form at the machine (Late), so delivered is no
    // proof the host typed every field; any other agent's delivered answer was typed whole.
    [Theory]
    [InlineData(AgentKind.Copilot, QuestionKind.Form, 1)]
    [InlineData(AgentKind.Claude, QuestionKind.Form, 2)]
    public void A_delivered_answer_counts_only_the_fields_a_Copilot_form_took(AgentKind agent, QuestionKind kind, int done)
    {
        var trace = Observed(agent, kind, 2);
        trace.Taken(1);
        var timeline = new DeliveryTimeline(TimeProvider.System, "answer", Guid.NewGuid(), _ => { });
        Assert.Equal(done, Read(trace, timeline, AnswerOutcome.Delivered).GetProperty("fieldsDone").GetInt32());
    }

    [Theory]
    [InlineData(CopilotAnswerTrace.ResumeResumed)]
    [InlineData(CopilotAnswerTrace.ResumeRedone)]
    public void A_form_recovered_then_unconfirmed_reports_the_confirmation_not_the_earlier_screen_check(string recovery)
    {
        var trace = Observed(AgentKind.Copilot, QuestionKind.Form, 2);
        trace.Failed(FormCheck.Message, 3);
        trace.Resume(recovery);
        var timeline = new DeliveryTimeline(TimeProvider.System, "answer", Guid.NewGuid(), _ => { });
        Assert.Equal("answer.unconfirmed", Read(trace, timeline, AnswerOutcome.Unconfirmed).GetProperty("reason").GetString());
        // The legacy line keeps the check that failed before the recovery.
        Assert.Contains($" check={CopilotFormScreen.Name(FormCheck.Message)}@3 ", trace.Line(new AnswerResult(AnswerOutcome.Unconfirmed)));
    }

    static CopilotAnswerTrace Observed(AgentKind agent, QuestionKind kind, int fields)
    {
        var trace = new CopilotAnswerTrace(TimeProvider.System, "r", "s");
        trace.Observe(new Session
        {
            Id = "s", Agent = agent, Status = SessionStatus.Waiting, StatusSince = DateTimeOffset.UnixEpoch, UpdatedAt = DateTimeOffset.UnixEpoch, Activity = new Activity(),
            Question = new Question { Id = "q", Kind = kind, Message = "m", AskedAt = DateTimeOffset.UnixEpoch,
                Fields = Enumerable.Range(0, fields).Select(i => new Field { Name = $"f{i}", Type = FieldType.Choice }).ToList() },
        }, "q");
        return trace;
    }

    static JsonElement Read(CopilotAnswerTrace trace, DeliveryTimeline timeline, AnswerOutcome outcome)
    {
        using var doc = JsonDocument.Parse(trace.Record(Guid.NewGuid(), null, timeline, new AnswerResult(outcome), null));
        return doc.RootElement.Clone();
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
            var line = trace.Record(Guid.NewGuid(), null, timeline, new AnswerResult(AnswerOutcome.Refused, Canary), Canary);
            Assert.DoesNotContain(Canary, line);
            using var doc = JsonDocument.Parse(line);
            Assert.Equal("form.not-shown." + CopilotFormScreen.Name(check), doc.RootElement.GetProperty("reason").GetString());
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("session").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("cliVersion").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("hostVersion").ValueKind);
            Assert.Equal(JsonValueKind.Null, doc.RootElement.GetProperty("stages").GetProperty("confirmed").ValueKind);
        }
        using var delivered = JsonDocument.Parse(trace.Record(Guid.NewGuid(), null, timeline, new AnswerResult(AnswerOutcome.Delivered), null));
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
