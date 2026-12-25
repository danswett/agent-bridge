using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

// #9516 review: sessions.answer to a Claude permission prompt the host holds (#1003 C1), end to end through the in-process relay with the real
// SessionService, broker and approval audit. Before the broker settles anything it meets what every answer meets: the machine read-only as it is
// now (G5), and a durable intent admitted first, refused when that cannot be written, with its terminal after. Nothing is typed.
[Trait("Category", "Network")]
public sealed class ClaudeHeldAnswerFlowTests : IAsyncLifetime
{
    const string Id = "99999999-9999-4999-8999-999999999999";
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    readonly Fixture f = new();
    readonly ClaudeApprovalBroker broker = new(wait: TimeSpan.FromMinutes(5));
    readonly Typist typist = new();
    readonly DeliveryGate gate = new();
    string? readOnly;
    bool person = true; Action? duringIntent, onReadOnly; // whether the relay classed the peer a person; what changes while the intent is written
    TestRelay relay = null!;
    SessionSource source = null!;
    Device host = null!;
    Device client = null!;

    string Profile => Path.Combine(f.Root, "gate");

    public async Task InitializeAsync()
    {
        var transcript = f.ClaudeTranscript(Id);
        f.ClaudeRegistration(Id, 900, transcript, "waiting", Fixture.T0.AddSeconds(30));
        f.Processes.Run(AgentKind.Claude, 900);
        Fixture.Append(transcript, Claude.User("deploy", 1), Claude.Assistant(2, "tool_use", Claude.ToolUse("tu9", "Bash", new System.Text.Json.Nodes.JsonObject { ["command"] = "echo hi" })));
        source = f.Source(claudeApprovals: broker.Held);
        relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        client = await relay.ConnectAsync(token, "Phone", "pwa");
    }

    public async Task DisposeAsync()
    {
        await relay.DisposeAsync();
        await source.DisposeAsync();
        f.Dispose();
    }

    void Serve(long maxBytes = AgentAuditLog.MaxBytes)
    {
        var audit = new AgentAuditLog(Profile, maxBytes: maxBytes) { OpenAppendStream = (file, o) => { Interlocked.Exchange(ref duringIntent, null)?.Invoke(); return new(file, o); } };
        var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), answers: new AnswerService(gate, source, f.Processes, new NoProbe(), new NoGuard(), typist, new AnswerOptions
        {
            CopilotHome = f.CopilotHome, PlatformSupported = true, AttemptLedgerPath = Path.Combine(f.Root, "profile", "answer-attempts.json"),
        }, null))
        {
            ClaudeApprovals = broker,
            ReadOnlyNow = () => { onReadOnly?.Invoke(); return readOnly; },
        };
        host.Hub.Handler = (channel, op, data) => service.HandleAsync(channel, op, data, null, audit, person: person);
    }

    List<AuditCommands.Row> Rows() => Directory.Exists(Profile) ? GateAuditProjection.Load(Profile).Rows : [];

    // The prompt held and listed, as the hook's approval.wait leaves it: the id the session lists it under.
    async Task<(Task<string?> Verdict, string Question)> HoldAsync()
    {
        var verdict = broker.Register(Id, "r-1", "Bash: echo hi")!;
        await source.RefreshAsync();
        var question = source.Get(Id)!.Question!;
        Assert.Equal(broker.Held(Id)!.Id, question.Id);
        return (verdict, question.Id);
    }

    async Task<SecureChannel> OpenAsync()
    {
        await client.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        return await client.Hub.OpenAsync(host.Id);
    }

    static async Task<(string Outcome, string? Reason)> AnswerAsync(SecureChannel ch, string question, string decision, string request, string? whole = null)
    {
        var response = await ch.RequestAsync(Ops.SessionAnswer, new { id = Id, question, request, fields = new { decision }, whole });
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        var result = response.GetProperty("result");
        return (result.GetProperty("outcome").GetString()!, result.TryGetProperty("reason", out var r) ? r.GetString() : null);
    }

    [Fact]
    public async Task A_persons_answer_is_admitted_to_the_audit_before_the_prompt_is_settled_and_its_terminal_follows()
    {
        Serve();
        var (verdict, question) = await HoldAsync();
        var ch = await OpenAsync();

        Assert.Equal(("delivered", (string?)null), await AnswerAsync(ch, question, "approve", Guid.NewGuid().ToString(), QuestionProtocol.Digest(source.GetUnbudgeted(Id)!.Question!)));

        Assert.Equal("allow", await verdict);
        var rows = Rows();
        Assert.Equal(new[] { "intent", "terminal" }, rows.Select(r => r.Gate!.Phase));
        Assert.Equal(("delivered", "relay"), (rows[1].Outcome, rows[1].Gate!.Path));
        Assert.Equal(0, typist.Calls);
    }

    async Task<string> StillHeldAfterAsync(string? whole = null) // outcome|reason|gate rows|held, of an answer that must leave the prompt held
    {
        Serve();
        var (verdict, question) = await HoldAsync();
        var (outcome, reason) = await AnswerAsync(await OpenAsync(), question, "approve", Guid.NewGuid().ToString(), whole);
        return $"{outcome}|{reason}|{string.Join(',', Rows().Select(r => r.Gate!.Phase == "intent" ? "intent" : $"terminal:{r.Outcome}"))}|{!verdict.IsCompleted && broker.Held(Id) is not null && typist.Calls == 0}";
    }

    [Fact]
    public async Task A_peer_the_relay_did_not_class_as_a_person_is_refused_before_any_intent()
    {
        person = false;
        Assert.Equal("refused|a Claude permission prompt is answered only by a person||True", await StillHeldAfterAsync());
    }

    [Fact]
    public async Task A_machine_made_read_only_while_the_intent_is_written_is_refused_and_recorded()
    {
        duringIntent = () => readOnly = "read-only now";
        Assert.Equal("refused|read-only now|intent,terminal:refused|True", await StillHeldAfterAsync());
    }

    [Fact]
    public async Task A_session_that_ended_while_the_intent_is_written_is_stale_and_recorded()
    {
        duringIntent = () => { f.Processes.Exit(AgentKind.Claude, 900); source.RefreshAsync().GetAwaiter().GetResult(); };
        Assert.Matches(@"^stale\|the session is no longer asking .*\|intent,terminal:refused\|True$", await StillHeldAfterAsync());
    }

    // #9634 review shapes: an answer naming another whole question (AnswerService.Whole), and one while a planned stop fences delivery.
    [Fact]
    public async Task An_answer_naming_another_whole_question_is_refused_and_the_prompt_still_held() =>
        Assert.Equal($"refused|{AnswerService.WholeChanged}||True", await StillHeldAfterAsync(whole: new string('0', 43)));

    [Fact]
    public async Task An_answer_while_a_planned_stop_fences_delivery_is_busy_and_the_prompt_still_held()
    {
        using var fence = await gate.PrepareStopAsync(Patience);
        Assert.Matches(@"^busy\|.*\|\|True$", await StillHeldAfterAsync());
    }

    [Fact]
    public async Task With_audit_on_a_prompt_the_session_did_not_list_at_the_first_read_is_stale_however_the_second_reads()
    {
        Serve();
        var verdict = broker.Register(Id, "r-1", "Bash: echo hi")!;
        var reads = 0; onReadOnly = () => { if (++reads == 2) { source.RefreshAsync().GetAwaiter().GetResult(); } };
        Assert.Equal("stale", (await AnswerAsync(await OpenAsync(), broker.Held(Id)!.Id, "approve", Guid.NewGuid().ToString())).Outcome);
        Assert.Equal((false, 0), (verdict.IsCompleted, Rows().Count));
    }

    [Fact]
    public async Task While_the_machine_is_read_only_now_a_held_prompt_is_refused_and_still_held()
    {
        Serve();
        var (verdict, question) = await HoldAsync();
        var ch = await OpenAsync();
        readOnly = "agent-ha-bridge is running for this user";

        Assert.Equal(("refused", readOnly), await AnswerAsync(ch, question, "approve", Guid.NewGuid().ToString()));

        Assert.False(verdict.IsCompleted);
        Assert.NotNull(broker.Held(Id));
        Assert.Empty(Rows());
        Assert.Equal(0, typist.Calls);
    }

    [Fact]
    public async Task An_answer_whose_intent_cannot_be_written_is_refused_and_the_prompt_still_held()
    {
        Serve(maxBytes: 0);
        var (verdict, question) = await HoldAsync();
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, question, "approve", Guid.NewGuid().ToString());

        Assert.Equal("refused", outcome);
        Assert.StartsWith("auditUnwritable", reason);
        Assert.False(verdict.IsCompleted);
        Assert.NotNull(broker.Held(Id));
        Assert.Equal(0, typist.Calls);
    }

    // #9516 P2b (docs/host-answers.md step 3): a phone that resends the answer, under its UUID or a new one, gets the first outcome and
    // nothing is settled or audited again; a different answer, or another device replaying the UUID, is a request of its own (stale here).
    [Fact]
    public async Task A_resent_answer_to_a_settled_held_prompt_gets_its_first_outcome_and_another_device_does_not()
    {
        Serve();
        var (verdict, question) = await HoldAsync();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        Assert.Equal(("delivered", (string?)null), await AnswerAsync(ch, question, "approve", request));
        Assert.Equal("allow", await verdict);

        Assert.Equal(("delivered", (string?)null), await AnswerAsync(ch, question, "approve", request));
        Assert.Equal(("delivered", (string?)null), await AnswerAsync(ch, question, "approve", Guid.NewGuid().ToString()));
        Assert.Equal(0, typist.Calls);
        Assert.Equal(2, Rows().Count);

        Assert.Equal("stale", (await AnswerAsync(ch, question, "deny", Guid.NewGuid().ToString())).Outcome);
        var laptop = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "Laptop", "pwa");
        await laptop.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        var other = await laptop.Hub.OpenAsync(host.Id);
        Assert.Equal("stale", (await AnswerAsync(other, question, "approve", request)).Outcome);
        Assert.Equal(0, typist.Calls);
        Assert.Equal(2, Rows().Count);
    }

    // The console nothing may be typed into: an answer the host settles itself types nothing, and neither does a resend.
    sealed class Typist : IConsoleInjector
    {
        public int Calls;
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "ok"));
        }
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) => Task.FromResult(new ConsoleScreen([], null));
    }
    sealed class NoProbe : IAgentHaBridgeProbe { public string? Active() => null; }
    sealed class NoGuard : ITargetGuard { public string? Refuse(int processId) => null; }
}
