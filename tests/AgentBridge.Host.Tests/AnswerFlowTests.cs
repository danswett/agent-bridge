using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

// session.answer end to end: a fixture Copilot session asking a question, read by the real
// SessionSource, answered by a client through the in-process relay, delivered by the real
// AnswerService into a fake injector that plays the CLI: it writes what the session would
// record into the transcript. Real keys into a real console are InjectorIntegrationTests.
[Trait("Category", "Network")]
public abstract class AnswerFlowTests : IAsyncLifetime
{
    const string Id = "88888888-8888-4888-8888-888888888888";
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    readonly Fixture f = new();
    readonly FakeProbe probe = new();
    // The CLI showing q1's form (Ask) unless a test draws another: every answer goes only into
    // the form at its field, as the screen shows it (#510 review).
    readonly FakeInjector injector = new() { Screen = () => WhichOne };

    static readonly List<string> WhichOne = Framed("Which one?", ["pick"], 0, ["  \u276F a", "    b", "    c"]);
    TestRelay relay = null!;
    SessionSource source = null!;
    Device host = null!;
    Device client = null!;
    string events = "";
    int second = 10;

    public async Task InitializeAsync()
    {
        events = f.CopilotSession(Id, 100, name: "Asking session");
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Ask("q1", 3));
        f.Processes.Run(AgentKind.Copilot, 100);
        source = new SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await source.RefreshAsync();
        relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        client = await relay.ConnectAsync(token, "Phone", "pwa");
        Serve(Answerer());
    }

    public async Task DisposeAsync()
    {
        await relay.DisposeAsync();
        await source.DisposeAsync();
        f.Dispose();
    }

    // resume: a form left part answered is finished, or reset, as a host does (ResumeWait); off,
    // it is left as it was, which the tests of a form stopped partway look at.
    AnswerService Answerer(bool platform = true, bool remoteApproval = true, TimeProvider? time = null, bool resume = false, TimeSpan? resumeWait = null, DeliveryGate? gate = null, Action<string>? onLog = null)
    {
        injector.Time = time ?? TimeProvider.System;
        return new(source, f.Processes, probe, new NoGuard(), injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome,
            PlatformSupported = platform,
            CopilotRemoteApproval = remoteApproval,
            ConfirmTimeout = TimeSpan.FromSeconds(2),
            PollInterval = TimeSpan.FromMilliseconds(25),
            Time = injector.Time,
            ResumeWait = resume ? resumeWait ?? TimeSpan.FromSeconds(2) : TimeSpan.Zero,
            ResumePoll = TimeSpan.FromMilliseconds(50),
            ResetWait = TimeSpan.FromMilliseconds(1500),
            FormRecheck = resume ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(2),
            WordsWait = resume ? TimeSpan.FromMilliseconds(500) : TimeSpan.FromSeconds(3),
        }, m => { lock (logged) { logged.Add(m); } onLog?.Invoke(m); }, gate);
    }

    // What the answer service logged, for its timing lines.
    readonly List<string> logged = [];

    void Serve(ISessionAnswerer answers) =>
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), answers: answers) { ReadOnly = () => probe.Reason }.HandleAsync;

    static string Ask(string id, int s) => Copilot.ToolStart(id, "ask_user", new
    {
        message = "Which one?",
        requestedSchema = new { properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } } }, required = new[] { "pick" } },
    }, s);

    string Recorded(string id, object content) =>
        Copilot.Event("human_response.recorded", new { toolCallId = id, requestId = "r", actor = "human_response", response = new { responseKind = "ask_user", content } }, second++);

    // Each end sees the other before the handshake, and the handshake is then decided by the
    // channel's own signal: ready, or failed (undeliverable, the peer gone, the relay ended). The
    // hub's 15 s default was a clock a loaded windows-latest runner outlasted with nothing failed
    // (#5392); HandshakeGuard only stops a hang, with what each end saw.
    Task<SecureChannel> OpenAsync() => ReplyChannel.OpenAsync(
        () => client.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience),
        () => host.Relay.WaitForPeerAsync(p => p.Id == client.Id, Patience),
        () => client.Hub.OpenAsync(host.Id, HandshakeGuard),
        () => $"client sees host {client.Relay.Presence.Any(p => p.Id == host.Id)}, relay {client.Relay.Completion.Status}, channels {client.Hub.ChannelCount}; "
            + $"host sees client {host.Relay.Presence.Any(p => p.Id == client.Id)}, relay {host.Relay.Completion.Status}, channels {host.Hub.ChannelCount}");

    static readonly TimeSpan HandshakeGuard = TimeSpan.FromMinutes(2);

    static async Task<(string Outcome, string? Reason)> AnswerAsync(SecureChannel ch, object fields, string? request = null, string question = "q1")
    {
        var response = await ch.RequestAsync(Ops.SessionAnswer, new { id = Id, question, request = request ?? Guid.NewGuid().ToString(), fields });
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        var result = response.GetProperty("result");
        return (result.GetProperty("outcome").GetString()!, result.TryGetProperty("reason", out var r) ? r.GetString() : null);
    }

    static async Task<string[]> CapabilitiesAsync(SecureChannel ch)
    {
        var hello = await ch.RequestAsync(Ops.Hello, new { });
        return [.. hello.GetProperty("result").GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!)];
    }

    public sealed partial class Early : AnswerFlowTests
    {
    [Fact]
    public async Task Hello_offers_answering_only_while_agent_ha_bridge_is_not_running_asked_afresh_each_time()
    {
        var ch = await OpenAsync();
        var offered = await CapabilitiesAsync(ch);
        Assert.Contains(Capabilities.SessionsAnswer, offered);
        Assert.Contains(Capabilities.SessionsApprove, offered);

        probe.Reason = "agent-ha-bridge is running for this user";
        Assert.Equal([Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus, HistoryProtocol.Capability, Capabilities.Load], await CapabilitiesAsync(ch));

        probe.Reason = null;
        Assert.Contains(Capabilities.SessionsAnswer, await CapabilitiesAsync(ch));
    }

    // A phone shows the machine read-only and why, rather than only leaving the controls out.
    [Fact]
    public async Task While_agent_ha_bridge_runs_hello_says_why_the_machine_is_read_only_and_not_once_it_stops()
    {
        var ch = await OpenAsync();
        static JsonElement Machine(JsonElement hello) => hello.GetProperty("result").GetProperty("machine");
        Assert.False(Machine(await ch.RequestAsync(Ops.Hello, new { })).TryGetProperty("readOnly", out _));

        probe.Reason = "agent-ha-bridge is running for this user (AgentBridgeDaemon); answer at the machine or through it";
        Assert.Equal(probe.Reason, Machine(await ch.RequestAsync(Ops.Hello, new { })).GetProperty("readOnly").GetString());

        probe.Reason = null;
        Assert.False(Machine(await ch.RequestAsync(Ops.Hello, new { })).TryGetProperty("readOnly", out _));
    }

    [Fact]
    public async Task Hello_offers_approving_permission_prompts_only_on_a_host_with_remote_approval_on()
    {
        Serve(Answerer(remoteApproval: false));
        var ch = await OpenAsync();

        var offered = await CapabilitiesAsync(ch);
        Assert.Contains(Capabilities.SessionsAnswer, offered);
        Assert.DoesNotContain(Capabilities.SessionsApprove, offered);
    }

    [Fact]
    public async Task A_host_on_a_platform_without_delivery_never_offers_answering_and_refuses_an_answer_untyped()
    {
        Serve(new UnsupportedPlatformAnswerer());
        var ch = await OpenAsync();

        Assert.Equal([Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus, HistoryProtocol.Capability, Capabilities.Load], await CapabilitiesAsync(ch));
        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });
        Assert.Equal(("refused", true), (outcome, reason!.Contains("platform")));

        Serve(Answerer(platform: false));
        Assert.Equal("refused", (await AnswerAsync(ch, new { pick = "b" })).Outcome);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task An_answer_the_transcript_then_records_is_delivered_after_typing_exactly_the_planned_keys()
    {
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        // The walk, held to the form at its field, then its Enter alone, held to the form as it
        // settled (#510 review).
        Assert.Equal(2, injector.Plans.Count);
        Assert.All(injector.Plans, p => Assert.Equal(100, p.Pid));
        Assert.Equal([(KeyPlan.Up + KeyPlan.Up + KeyPlan.Down, false)], injector.Plans[0].Plan.Sends.Select(s => (s.Text, s.Enter)));
        Assert.True(HasEnterOnly(injector.Plans[1].Plan) && HeldTo(injector.Plans[1].Plan, "pick:"));
    }

    [Fact]
    public async Task A_matching_answer_followed_at_once_by_the_call_failing_is_unconfirmed()
    {
        // The failure follows once the answerer has seen the answer alone and waits for the
        // call's completion, on its own clock, well inside the second it allows for one. It used
        // to follow 300 ms of real time later, which a loaded runner could stretch past that
        // second, and the answer read delivered (#508).
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        injector.OnInject = () =>
        {
            Fixture.Append(events, Recorded("q1", new { pick = "b" }));
            clock.OnNextWait(() => Fixture.Append(events, Copilot.ToolDone("q1", second++, success: false)));
        };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("unconfirmed", outcome);
        Assert.Contains("error", reason);
        Assert.DoesNotContain("at the machine", reason);
    }

    [Fact]
    public async Task A_different_recorded_answer_or_none_at_all_is_unconfirmed_never_delivered()
    {
        var ch = await OpenAsync();

        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "c" })); } };
        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });
        Assert.Equal("unconfirmed", outcome);
        Assert.Contains("different answer", reason);
        Assert.DoesNotContain("at the machine", reason);

        // A fresh question, which the session never answers.
        Fixture.Append(events, Ask("q2", second++));
        await source.RefreshAsync();
        injector.OnInject = null;
        (outcome, reason) = await AnswerAsync(ch, new { pick = "a" }, question: "q2");
        Assert.Equal("unconfirmed", outcome);
        Assert.Contains("did not record an answer", reason);
        Assert.DoesNotContain("at the machine", reason);
        // Each typed once: its walk, then its Enter alone.
        Assert.Equal(4, injector.Plans.Count);
    }

    [Fact]
    public async Task An_answer_to_a_question_no_longer_asked_is_stale_and_types_nothing()
    {
        var ch = await OpenAsync();

        Assert.Equal("stale", (await AnswerAsync(ch, new { pick = "b" }, question: "q0")).Outcome);

        // Answered at the machine a moment ago: the transcript says so before the host's own
        // view has caught up, and the transcript is what is checked just before typing.
        Fixture.Append(events, Recorded("q1", new { pick = "a" }));
        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });
        Assert.Equal(("stale", "the question has already been answered"), (outcome, reason));
        Assert.Empty(injector.Plans);
    }

    // Copilot on #837: a new CLI resumed the session after it asked. The host's view may still list the
    // question, but keys typed for it would go to whatever the new CLI shows: refused as stale.
    [Fact]
    public async Task An_answer_to_a_question_asked_before_the_session_was_resumed_is_stale_and_types_nothing()
    {
        var ch = await OpenAsync();
        Fixture.Append(events, Copilot.Event("session.resume", new { }, second++));

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("stale", outcome);
        Assert.Contains("resumed in a new Copilot CLI", reason);
        Assert.Empty(injector.Plans);
    }

    // #173: the session's own question is the one listed while a delegate's permission prompt
    // also waits, and the CLI may be showing that dialog: keys typed for the form could approve
    // it. The transcript is read just before typing, as the host's view may be a pass behind.
    [Fact]
    public async Task An_answer_while_a_delegates_permission_prompt_also_waits_is_refused_and_types_nothing()
    {
        var ch = await OpenAsync();
        Fixture.Append(events, Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, second++, "helper"),
            Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], second++));

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("refused", outcome);
        Assert.Contains("more than one prompt", reason);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task A_second_answer_to_a_session_while_one_is_being_typed_is_busy()
    {
        var release = new TaskCompletionSource();
        injector.Gate = release.Task;
        injector.OnInject = () => Fixture.Append(events, Recorded("q1", new { pick = "b" }));
        var ch = await OpenAsync();

        var first = AnswerAsync(ch, new { pick = "b" });
        await injector.Started.Task.WaitAsync(Patience);
        var second = await AnswerAsync(ch, new { pick = "c" });
        release.SetResult();

        Assert.Equal("busy", second.Outcome);
        Assert.Equal("delivered", (await first).Outcome);
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task An_answer_waiting_for_another_sessions_typing_checks_its_question_again_once_its_turn_comes()
    {
        const string Second = "77777777-7777-4777-8777-777777777777";
        var other = f.CopilotSession(Second, 200, name: "Second session");
        Fixture.Append(other, Copilot.User("go", 1), Ask("r1", 2));
        f.Processes.Run(AgentKind.Copilot, 200);
        await source.RefreshAsync();
        var gate = new DeliveryGate { TypingQueued = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        Serve(Answerer(gate: gate));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        injector.Gate = release.Task;
        injector.OnInject = () => Fixture.Append(events, Recorded("q1", new { pick = "b" }));
        var ch = await OpenAsync();

        var first = AnswerAsync(ch, new { pick = "b" });
        await injector.Started.Task.WaitAsync(Patience);
        var waiting = ch.RequestAsync(Ops.SessionAnswer, new { id = Second, question = "r1", request = Guid.NewGuid().ToString(), fields = new { pick = "a" } });
        try
        {
            await gate.TypingQueued.Task.WaitAsync(Patience);
            // Only one answer is typed at a time, and the second session's question is answered
            // at the machine while it waits.
            Assert.Single(injector.Attempts);
            Assert.False(waiting.IsCompleted);
            Fixture.Append(other, Recorded("r1", new { pick = "c" }));
        }
        finally { release.TrySetResult(); }

        Assert.Equal("delivered", (await first).Outcome);
        var result = (await waiting).GetProperty("result");
        Assert.Equal(("stale", "the question has already been answered"), (result.GetProperty("outcome").GetString(), result.GetProperty("reason").GetString()));
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task Refused_stale_and_busy_outcomes_are_remembered_too_and_a_repeat_types_nothing()
    {
        var ch = await OpenAsync();

        // Refused while agent-ha-bridge runs; a repeat after it stops is still that outcome.
        probe.Reason = "agent-ha-bridge is running for this user";
        var refusedId = Guid.NewGuid().ToString();
        Assert.Equal("refused", (await AnswerAsync(ch, new { pick = "b" }, refusedId)).Outcome);
        probe.Reason = null;
        Assert.Equal(("refused", "agent-ha-bridge is running for this user"), await AnswerAsync(ch, new { pick = "b" }, refusedId));

        // Stale for a question not asked; the same request stays stale (an id belongs to its question).
        var staleId = Guid.NewGuid().ToString();
        Assert.Equal("stale", (await AnswerAsync(ch, new { pick = "b" }, staleId, question: "q0")).Outcome);
        Assert.Equal("stale", (await AnswerAsync(ch, new { pick = "b" }, staleId, question: "q0")).Outcome);

        // Busy behind another answer; repeated once that one has finished, still busy.
        var release = new TaskCompletionSource();
        injector.Gate = release.Task;
        injector.OnInject = () => Fixture.Append(events, Recorded("q1", new { pick = "b" }));
        var first = AnswerAsync(ch, new { pick = "b" });
        await injector.Started.Task.WaitAsync(Patience);
        var busyId = Guid.NewGuid().ToString();
        Assert.Equal("busy", (await AnswerAsync(ch, new { pick = "c" }, busyId)).Outcome);
        release.SetResult();
        Assert.Equal("delivered", (await first).Outcome);
        Assert.Equal("busy", (await AnswerAsync(ch, new { pick = "c" }, busyId)).Outcome);

        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task A_repeated_request_returns_the_first_outcome_and_never_types_again()
    {
        var release = new TaskCompletionSource();
        injector.Gate = release.Task;
        injector.OnInject = () => Fixture.Append(events, Recorded("q1", new { pick = "b" }));
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var first = AnswerAsync(ch, new { pick = "b" }, request);
        await injector.Started.Task.WaitAsync(Patience);
        // Resent while the first is still being typed, then again on a new channel after.
        var during = AnswerAsync(ch, new { pick = "b" }, request);
        release.SetResult();
        var again = await AnswerAsync(await OpenAsync(), new { pick = "b" }, request);

        Assert.Equal("delivered", (await first).Outcome);
        Assert.Equal("delivered", (await during).Outcome);
        Assert.Equal("delivered", again.Outcome);
        Assert.Single(injector.Plans);
    }
    }

    // ---- a field that opens with its default typed in (#662) ----

    // An option list, then a number the prompt opens with 3 already in it.
    static string AskDays(string id, int s) => Copilot.ToolStart(id, "ask_user", new
    {
        message = "How many?",
        requestedSchema = new { properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } }, days = new { type = "integer", @default = 3 } }, required = new[] { "pick" } },
    }, s);

    // Two fields, so typed field by field (#510): the CLI shows each in turn, and records the
    // answer once both have taken their Enter.
    async Task AskDaysAsync(object recorded)
    {
        // q1 answered and done first: a session's own questions are asked one at a time.
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++), AskDays("q2", second++));
        await source.RefreshAsync();
        boxes.Add("days");
        prefills["days"] = "3";
        injector.Screen = () => FieldsScreen(["pick", "days"], message: "How many?");
        injector.OnInject = () => { if (Enters() == 2) { Fixture.Append(events, Recorded("q2", recorded)); } };
    }

    public sealed partial class Early : AnswerFlowTests
    {
    // Owner decision (Nov 23): a required multi-select needs at least one choice, for Copilot as for every agent. The
    // shared check refuses the empty list before any key is planned, so nothing is typed and the question stays open.
    [Fact]
    public async Task A_required_multi_select_answered_with_nothing_ticked_is_refused_with_nothing_typed_and_stays_answerable()
    {
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++),
            Copilot.ToolStart("q2", "ask_user", new
            {
                message = "Which?",
                requestedSchema = new { properties = new { l = new { type = "array", items = new { @enum = new[] { "a", "b" } } } }, required = new[] { "l" } },
            }, second++));
        await source.RefreshAsync();
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { l = Array.Empty<string>() }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.EndsWith("\"l\" needs an answer", reason);
        Assert.Empty(injector.Plans);
        Assert.Equal("q2", source.Get(Id)?.Question?.Id);
    }

    [Fact]
    public async Task An_answer_that_would_be_added_to_a_pre_filled_default_is_refused_with_nothing_typed_and_the_question_stays_answerable()
    {
        await AskDaysAsync(new { pick = "b", days = 3 });
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b", days = 33 }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.EndsWith("answer at the machine (this field has a pre-filled default)", reason);
        Assert.Empty(injector.Attempts);
        Assert.Empty(injector.Plans);
        // Nothing typed, so it may still be answered: with the default, left as it is.
        Assert.Equal("delivered", (await AnswerAsync(ch, new { pick = "b", days = 3 }, question: "q2")).Outcome);
        // The list's keys, its Enter, then the default's Enter alone: nothing typed into it.
        Assert.Equal(3, injector.Plans.Count);
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan) && HeldTo(injector.Plans[^1].Plan, "Field: days"));
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text.Contains('3')));
    }

    [Fact]
    public async Task A_pre_filled_default_kept_is_delivered_once_however_often_the_request_is_resent()
    {
        await AskDaysAsync(new { pick = "a", days = 3 });
        var release = new TaskCompletionSource();
        injector.Gate = release.Task;
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var first = AnswerAsync(ch, new { pick = "a", days = 3 }, request, "q2");
        await injector.Started.Task.WaitAsync(Patience);
        var during = AnswerAsync(ch, new { pick = "a", days = 3 }, request, "q2");
        release.SetResult();
        var again = await AnswerAsync(await OpenAsync(), new { pick = "a", days = 3 }, request, "q2");

        Assert.Equal(["delivered", "delivered", "delivered"], [(await first).Outcome, (await during).Outcome, again.Outcome]);
        // Typed once: the list's keys, its Enter and the default's Enter, and nothing more.
        Assert.Equal(3, injector.Plans.Count);
        Assert.Equal(3, injector.Attempts.Count);
        // Left as it opened: the 3 is never typed, which would make it 33.
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text.Contains('3')));
    }
    }

    // ---- a form's words and their Enter (#467) ----

    const string Feedback = "Very close. The middle bar does not connect all the way";

    // The question the owner's answer went to, in small: an option list, then optional text.
    static string AskForm(string id, int s) => Copilot.ToolStart(id, "ask_user", new
    {
        message = "Approve the mark?",
        requestedSchema = new
        {
            properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } }, feedback = new { type = "string", title = "Feedback (optional)" } },
            required = new[] { "pick" },
        },
    }, s);

    // q1 answered and done, then the form asked as q2.
    async Task AskFormAsync()
    {
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++), AskForm("q2", second++));
        await source.RefreshAsync();
    }

    static readonly object FormAnswer = new { pick = "b", feedback = Feedback };

    static async Task<JsonElement> AnswerResultAsync(SecureChannel ch, object fields, string request, string question = "q2")
    {
        // The host types and confirms each field before it answers; a loaded runner can take that past the channel's default 15 s
        // (https://github.com/danswett/agent-bridge/issues/8033), so the wait here only bounds a failure.
        var response = await ch.RequestAsync(Ops.SessionAnswer, new { id = Id, question, request, fields }, TimeSpan.FromSeconds(60));
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        return response.GetProperty("result");
    }

    static string? Stage(JsonElement result) => result.TryGetProperty("stage", out var s) ? s.GetString() : null;

    // The CLI's screen: the option list, its caret moved once its keys have gone, until it takes
    // an Enter; then the text field, with the words once it has drawn them. Before is what else
    // the option list shows; hint, what else the text field does. Framed as Copilot draws the
    // form (Framed), so the host can tell it is at that field.
    static List<string> FormScreen(bool field, bool words, string? before = null, bool moved = false, string? hint = null)
    {
        string[] labels = ["pick", "Feedback (optional)"];
        if (field)
        {
            List<string> rows = [];
            if (hint is not null) { rows.Add(hint); }
            return Framed("Approve the mark?", labels, 1, [.. rows, .. Input(words ? Feedback : "")], colon: false);
        }
        List<string> list = [];
        if (before is not null) { list.Add(before); }
        return Framed("Approve the mark?", labels, 0, [.. list, moved ? "    a" : "  ❯ a", moved ? "  ❯ b" : "    b", "    c"]);
    }

    // A text field's input as Copilot CLI 1.0.105 draws it (`Fxn`, `qc` with no side borders): a
    // rule above and below, the first row "❯ " and the words, the rows they wrap onto indented,
    // with no edge down either side. Wrapped at `wrap` columns of words when given.
    static IEnumerable<string> Input(string words, int wrap = 0)
    {
        var rows = wrap > 0 && words.Length > wrap ? Enumerable.Range(0, (words.Length + wrap - 1) / wrap).Select(i => words.Substring(i * wrap, Math.Min(wrap, words.Length - i * wrap))).ToList() : [words];
        return [" ──────────────", .. rows.Select((r, i) => i == 0 ? $" ❯ {r}" : $"   {r}"), " ──────────────"];
    }

    // The same input with Copilot CLI 1.0.107's prompt frame on, which it was with no setting at
    // all for the account #1123 was reported from (`Ud`, `PROMPT_FRAME`): a row of "▄" above and
    // of "▀" below, as wide, no sides, the caret one column in. Drawn as the CLI drew its own
    // framed rows on a screen read on Copilot CLI 1.0.107 (` ▄▄▄…`, `  ❯ text`, `    more`,
    // ` ▀▀▀…`), 66 columns of edge as in a window 68 wide.
    static IEnumerable<string> FramedInput(string words)
    {
        var edge = new string('\u2584', 66);
        return [$" {edge}", $"  ❯ {words}", $" {new string('\u2580', 66)}"];
    }

    static readonly string[] FormLabels = ["pick", "Feedback (optional)"];

    // The form at its text field with the prompt frame on, `words` in its box.
    static List<string> FramedField(string words) => Framed("Approve the mark?", FormLabels, 1, [.. FramedInput(words)], colon: false);

    static global::AgentBridge.Host.Delivery.Copilot.CopilotForm FormOfTwo() => global::AgentBridge.Host.Delivery.Copilot.CopilotForm.Read(JsonSerializer.SerializeToElement(new
    {
        message = "Approve the mark?",
        requestedSchema = new
        {
            properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } }, feedback = new { type = "string", title = "Feedback (optional)" } },
            required = new[] { "pick" },
        },
    })).Form!;

    public sealed partial class Early : AnswerFlowTests
    {
    [Fact]
    public void A_text_box_in_the_prompt_frame_with_nothing_in_it_is_untouched_and_holds_the_words_once_they_are_drawn()
    {
        var form = FormOfTwo();

        Assert.True(global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Untouched(FramedField(""), form, 1));
        Assert.False(global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Untouched(FramedField("9"), form, 1));
        Assert.True(global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Holds(FramedField(Feedback), form, 1, Feedback));
        Assert.False(global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Holds(FramedField($"9{Feedback}"), form, 1, Feedback));
    }

    [Theory]
    // Edges of both kinds, a frame edge left over from another box, edges of different widths
    // or a caret not one column in: none is the one box the field draws, so the field is not
    // read as untouched and no key goes into it.
    [InlineData(" ──────────────", "  ❯", " ▀▀▀▀▀▀▀▀▀▀▀▀▀▀")]
    [InlineData(" ▄▄▄▄▄▄▄▄▄▄▄▄▄▄", "  ❯", " ▀▀▀▀▀▀▀▀▀▀▀▀▀")]
    [InlineData(" ▄▄▄▄▄▄▄▄▄▄▄▄▄▄", " ❯", " ▀▀▀▀▀▀▀▀▀▀▀▀▀▀")]
    [InlineData(" ▄▄▄▄▄▄▄▄▄▄▄▄▄▄", "  ❯", " ▄▄▄▄▄▄▄▄▄▄▄▄▄▄")]
    public void A_text_box_drawn_with_edges_that_do_not_make_one_frame_is_not_read_as_untouched(string top, string caret, string bottom)
    {
        var rows = Framed("Approve the mark?", FormLabels, 1, [top, caret, bottom], colon: false);

        Assert.False(global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Untouched(rows, FormOfTwo(), 1));
    }

    [Fact]
    public async Task A_two_field_form_whose_text_box_the_CLI_draws_in_its_prompt_frame_is_answered_whole()
    {
        // The owner's two-field forms on Copilot CLI 1.0.107 (#1123): the box drawn in the
        // prompt frame was read as no box, so the text field as already typed into; the choice
        // went, the words never did, and the reset's Esc cancelled the form.
        Serve(Answerer(resume: true));
        await AskFormAsync();
        injector.Screen = () => Picked() ? FramedField(WordsTyped() ? Feedback : "") : FormScreen(false, false, moved: Moved());
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, Enters());
        Assert.Single(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
        Assert.False(Escaped());
    }

    [Fact]
    public async Task A_text_field_refused_before_any_key_went_into_it_gets_no_key_at_all_not_even_an_Esc()
    {
        // As on the owner's machine, but the box really does show something typed at the machine:
        // the choice goes, the text field is refused, and the whole wait for a resume passes.
        // Nothing of the answer is in the box, so there is nothing to take back: an Esc would
        // only cancel the form, the choice the session took with it (#1123).
        Serve(Answerer(resume: true));
        await AskFormAsync();
        injector.Screen = () => Picked() ? FramedField("9") : FormScreen(false, false, moved: Moved());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        var reason = result.GetProperty("reason").GetString()!;
        Assert.Contains("entered \"pick\" but typed nothing into \"Feedback (optional)\", and cancelled nothing", reason);
        Assert.Contains("finish it there", reason);
        Assert.False(result.TryGetProperty("code", out _));
        // The list's keys and its Enter, and nothing after them: no words, no Enter, no Esc.
        Assert.Equal(2, injector.Plans.Count);
        Assert.Equal(1, Enters());
        Assert.Equal(0, injector.Plans.Count(p => IsEscape(p.Plan)));
        Assert.Contains("resume=left resumes=0", await AttemptLineAsync());
    }
    }

    // Copilot CLI 1.0.105's ask_user form (cli-main.js `MIo`, `Uxn`, `Ft`) at field `at`: its
    // heading and question between two rules, a tab bar naming every field when there is more
    // than one, the field's own heading over its body, and the key hints. The heading is
    // `<title ?? name>:` for a list, Yes/No or multi-select, and without the colon (`colon`
    // false) for a text or number box (`Fxn`, `Lxn`). The question is drawn line by line, each
    // wrapped at `wrap` columns when given; with `marked`, the tab bar puts the field being
    // answered in brackets, as it does without colour.
    static List<string> Framed(string message, string[] labels, int at, IEnumerable<string> body, int wrap = 0, bool marked = false, bool colon = true)
    {
        List<string> hints = ["enter accept"];
        if (labels.Length > 1 && at < labels.Length - 1) { hints.Add("tab next"); }
        if (labels.Length > 1 && at > 0) { hints.Add("shift+tab prev"); }
        hints.AddRange(["ctrl+d decline", "esc cancel"]);
        List<string> rows = ["────────────────────────", " Copilot needs information.", .. message.Split('\n').SelectMany(line => Wrapped(line, wrap)).Select(l => $" {l}"), ""];
        if (labels.Length > 1) { rows.AddRange([TabBar(labels, at, marked), ""]); }
        // A line break in a title or the question is drawn as rows of their own, as Ink does.
        List<string> drawn = [.. rows, $" {labels[at]}{(colon ? ":" : "")}", .. body, "", $" {string.Join(" · ", hints)}", "────────────────────────"];
        return [.. drawn.SelectMany(r => r.Split('\n', '\r'))];
    }

    // The whole tab bar's row as `Da` draws it at field `at` (inside the frame's paddingX 1):
    // each label ` <label> `, gaps of one, the selected one `[<label>]` with `marked`.
    static string TabBar(string[] labels, int at, bool marked) =>
        $" {string.Join(" ", labels.Select((l, i) => marked && i == at ? $"[{l}]" : $" {l} "))}";

    // A line as a console `wrap` columns wide breaks it between words; whole when wrap is 0.
    static IEnumerable<string> Wrapped(string line, int wrap)
    {
        if (wrap <= 0) { yield return line; yield break; }
        var row = "";
        foreach (var word in line.Split(' '))
        {
            if (row.Length > 0 && row.Length + 1 + word.Length > wrap) { yield return row; row = ""; }
            row = row.Length == 0 ? word : $"{row} {word}";
        }
        yield return row;
    }

    // A permission prompt drawn where the form was, as Copilot draws one (docs/host-answers.md).
    static readonly List<string> PermissionPrompt = ["Allow Copilot to run this command?", "  ❯ 1. Yes", "    2. No"];

    static bool HasEnterOnly(KeyPlan plan) => plan.Sends is [{ Text: "", Enter: true }];

    // The option list has taken its Enter, and the form moved to the text field.
    bool Picked() => injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Enter));

    bool Moved() => injector.Plans.Count > 0;

    bool WordsTyped() => injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Text == Feedback));

    // The Enter that submits the words: alone, after them.
    bool Submits(KeyPlan plan) => HasEnterOnly(plan) && WordsTyped();

    // A CLI that moves to the text field once the option is picked, and draws the words as soon
    // as they are typed.
    void DrawsWords() => injector.Screen = () => FormScreen(Picked(), WordsTyped(), moved: Moved());

    public sealed partial class Early : AnswerFlowTests
    {
    [Fact]
    public async Task A_forms_words_the_CLI_is_slow_to_draw_get_their_Enter_only_once_they_show_on_its_screen()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        await AskFormAsync();
        long? typedAt = null;
        injector.Shows = Feedback;
        injector.Screen = () => FormScreen(Picked(), typedAt is { } at && clock.GetElapsedTime(at) >= TimeSpan.FromMilliseconds(700), moved: Moved());
        injector.OnInject = () =>
        {
            var plan = injector.Plans[^1].Plan;
            // A busy CLI takes the words in, and draws them, well after they were typed.
            if (plan.Sends.Any(s => s.Text == Feedback)) { typedAt = clock.GetTimestamp(); }
            if (Submits(plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(4, injector.Plans.Count);
        // The option list's keys, then its Enter alone, then the words with no Enter of their own.
        Assert.DoesNotContain(injector.Plans[0].Plan.Sends, s => s.Enter || s.Text == Feedback);
        Assert.True(HasEnterOnly(injector.Plans[1].Plan));
        Assert.Equal((Feedback, false), (Assert.Single(injector.Plans[2].Plan.Sends).Text, injector.Plans[2].Plan.Sends[0].Enter));
        // Their Enter alone, and only once the screen showed them.
        Assert.True(HasEnterOnly(injector.Plans[3].Plan));
        Assert.True(injector.At[3] >= injector.SeenAt, $"Enter at {injector.At[3]:O}, words seen at {injector.SeenAt:O}");
    }

    [Fact]
    public async Task Words_in_a_text_field_whose_hints_say_esc_clear_as_on_CLI_1_0_106_still_get_their_Enter()
    {
        // Copilot CLI 1.0.106 says "esc clear" in place of "esc cancel" while a text field holds
        // words (Esc then empties it). Read as no hints of the form, every typed answer was left
        // unsubmitted, its words on screen (#1123).
        await AskFormAsync();
        injector.Screen = () => [.. FormScreen(Picked(), WordsTyped(), moved: Moved())
            .Select(r => Picked() && WordsTyped() ? r.Replace("esc cancel", "esc clear", StringComparison.Ordinal) : r)];
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
    }

    [Fact]
    public async Task An_option_list_whose_hints_say_esc_clear_is_not_read_as_the_questions_form()
    {
        // Only a text or number field says "esc clear"; a list that does is not as the CLI draws it.
        await AskFormAsync();
        injector.Screen = () => [.. FormScreen(false, false).Select(r => r.Replace("esc cancel", "esc clear", StringComparison.Ordinal))];
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, FormAnswer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Empty(injector.Attempts);
        Assert.Contains("check=hints@", (await AttemptLineAsync()));
    }

    [Fact]
    public async Task Words_are_counted_on_the_field_they_go_to_not_on_the_screen_before_the_keys_that_open_it()
    {
        // The option list shows the same words (an earlier answer quoted in the question, say),
        // and the text field does not until they are typed. Counted before the option's keys,
        // they would seem to be there already, and typing them would not seem to add them.
        await AskFormAsync();
        injector.Screen = () => FormScreen(Picked(), WordsTyped(), before: $"  Last time: {Feedback}", moved: Moved());
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
    }
    }

    // A form of one text field titled "Data", whose box shows `typed`, and with `elsewhere` a
    // row above the form, where the session's own output is.
    async Task AskDataAsync(string title = "Data")
    {
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++), Copilot.ToolStart("q2", "ask_user", new
        {
            message = "Notes?",
            requestedSchema = new { properties = new { data = new { type = "string", title } } },
        }, second++));
        await source.RefreshAsync();
    }

    static List<string> DataScreen(string typed, string? elsewhere = null) =>
        [.. elsewhere is null ? Array.Empty<string>() : [elsewhere], .. Framed("Notes?", ["Data"], 0, Input(typed), colon: false)];

    public sealed partial class Early : AnswerFlowTests
    {
    [Fact]
    public async Task Words_are_looked_for_in_the_field_they_are_typed_into_not_across_the_rows_beside_it()
    {
        // The title over the box ends "a", and the hints under it start "e": read across the
        // whole screen as one, "Data" and "enter accept" already showed "ae", so the "ae" typed
        // between them never showed more often and their Enter was never pressed (#510 review,
        // Copilot 4480874526).
        await AskDataAsync();
        injector.Screen = () => DataScreen(injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Text == "ae")) ? "ae" : "");
        injector.OnInject = () => { if (HasEnterOnly(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", new { data = "ae" })); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { data = "ae" }, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, injector.Plans.Count);
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
    }

    [Fact]
    public async Task Words_that_show_beside_the_field_but_not_in_it_get_no_Enter()
    {
        // The CLI never draws them in the box; the session's output above the form shows them
        // once they are typed. That is not the field taking them in, so their Enter stays
        // unpressed: read across the whole screen, it went.
        await AskDataAsync();
        injector.Screen = () => DataScreen("", injector.Plans.Count > 0 ? "ae" : null);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { data = "ae" }, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("not submitted", result.GetProperty("reason").GetString());
        Assert.Equal(("ae", false), (Assert.Single(Assert.Single(injector.Plans).Plan.Sends).Text, injector.Plans[0].Plan.Sends[0].Enter));
    }

    [Theory]
    // A text box draws no placeholder: words reading as an Other box's, whole or cut short, are
    // the answer, not an empty box (#510 review, Copilot 4482568470).
    [InlineData("Type your answer...")]
    [InlineData("Type\u2026")]
    public async Task Words_in_a_text_box_reading_as_an_Other_boxs_placeholder_get_their_Enter(string words)
    {
        await AskDataAsync();
        injector.Screen = () => DataScreen(injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Text == words)) ? words : "");
        injector.OnInject = () => { if (HasEnterOnly(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", new { data = words })); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { data = words }, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, injector.Plans.Count);
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
    }

    [Fact]
    public async Task Words_the_field_wraps_onto_a_second_row_are_found_across_the_wrap_and_get_their_Enter()
    {
        // As Copilot CLI 1.0.105 draws a long answer: its first row "❯ " and the rest indented,
        // with no edge down either side, so the words' end runs across the wrap. Read row by row,
        // it showed nowhere, and the Enter was withheld (#510 review, Trust on 8335427d).
        await AskDataAsync();
        const string Long = "The bar is close but the middle stroke stops short of the join";
        injector.Screen = () => Framed("Notes?", ["Data"], 0, Input(injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Text == Long)) ? Long : "", wrap: Long.Length - 5), colon: false);
        injector.OnInject = () => { if (HasEnterOnly(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", new { data = Long })); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { data = Long }, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, injector.Plans.Count);
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
    }

    [Fact]
    public async Task Words_a_fields_label_already_says_are_not_taken_for_the_words_typed_into_it()
    {
        // The field is titled with the words, and the hints run on from it; the CLI never draws
        // what was typed. Only the field's input is read, so their Enter stays unpressed.
        await AskDataAsync(title: "Data ae");
        injector.Screen = () => Framed("Notes?", ["Data ae"], 0, Input(""), colon: false);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { data = "ae" }, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("not submitted", result.GetProperty("reason").GetString());
        Assert.Equal(("ae", false), (Assert.Single(Assert.Single(injector.Plans).Plan.Sends).Text, injector.Plans[0].Plan.Sends[0].Enter));
    }
    }

    // ---- Other words in a lone option list (#510 review, Trust on 5c1d5147) ----

    const string OtherWords = "DuckDB, for the analytics";

    // q1's list as a live Copilot CLI 1.0.105 session draws it (`Dxn` with onExternalFreeform):
    // its options and the Other row; once the Down past the last option opens Other, that row is
    // a label alone, and the words are taken in a box of the session's own (`bOe`, in
    // pinnedFooterContent) drawn apart from the form, above or below it by the footer's mode,
    // which is not drawn here: nothing is typed into it.
    static List<string> OtherScreen(bool open) => Framed("Which one?", ["pick"], 0, open
        ? ["    a", "    b", "    c", "  ❯ Other (type your answer below)"]
        : ["  ❯ a", "    b", "    c", "    Other (type your answer)"]);

    // #7947: the box as Copilot CLI 1.0.103 and 1.0.128 draw it (captured live, Dec 16): the session's own prompt row between
    // two rules, straight under the form. The console's cursor is the box's caret: at its first cell while it is empty.
    const string OwnWords = "DuckDB";
    const string Rule24 = "────────────────────────";
    static List<string> OtherBoxScreen(string box) => [.. OtherScreen(open: true), Rule24, box, Rule24];

    // The session as it answers each write: the walk opens the box, the words show in it, Enter records them.
    void TakesOther(string opened = "❯ Type your answer...", int caret = 2, Func<string, string>? shows = null)
    {
        var (open, typed) = (false, "");
        injector.Screen = () => open ? OtherBoxScreen(typed.Length == 0 ? opened : (shows ?? (w => $"❯ {w}"))(typed)) : OtherScreen(open: false);
        injector.Cursor = () => open ? new ScreenCell(typed.Length == 0 ? caret : 2 + typed.Length, OtherScreen(open: true).Count + 1) : null;
        injector.OnInject = () =>
        {
            var plan = injector.Plans[^1].Plan;
            if (!open) { open = true; }
            else if (plan.Sends is [{ Enter: false, Text: { Length: > 0 } words }]) { typed = words; }
            else if (HasEnterOnly(plan)) { Fixture.Append(events, Recorded("q1", new { pick = typed })); }
        };
    }

    public sealed partial class Early : AnswerFlowTests
    {
    [Fact]
    public async Task An_Other_answer_to_a_lone_list_is_typed_into_the_empty_answer_box_held_to_it_and_delivered_once_recorded()
    {
        TakesOther();
        var ch = await OpenAsync();
        var field = Assert.Single(source.Get(Id)!.Question!.Fields);
        Assert.Equal((true, null), (field.AllowOther, field.OtherUnavailable));

        var result = await AnswerResultAsync(ch, new { pick = new { other = OwnWords } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        // Three writes: the walk held to the form, the words held to the empty box and the cursor at its first cell, Enter held
        // to the box reading as exactly the words with the cursor after them.
        Assert.Equal(3, injector.Plans.Count);
        var (walk, words, enter) = (injector.Plans[0].Plan.Sends[0], injector.Plans[1].Plan.Sends[0], injector.Plans[2].Plan.Sends[0]);
        Assert.Equal((KeyPlan.Up + KeyPlan.Up + KeyPlan.Down + KeyPlan.Down + KeyPlan.Down, false), (walk.Text, walk.Enter));
        Assert.Equal((OwnWords, false), (words.Text, words.Enter));
        Assert.Contains(words.Checks!, c => c.Kind == ScreenCheck.CursorAt && c.Values is ["2"]);
        Assert.Contains(words.Expect!, e => e.Text == "❯ Type your answer...");
        Assert.Equal(("", true), (enter.Text, enter.Enter));
        // The Enter goes in the read that holds the box to the words, and only while the question is still asked as the key lands.
        Assert.Equal(0, enter.EnterDelayMs);
        Assert.NotNull(injector.Plans[2].Plan.Final);
        Assert.Contains(enter.Checks!, c => c.Kind == ScreenCheck.CursorAt && c.Values is ["8"]);
        Assert.Contains(enter.Expect!, e => e.Text == "❯ " + OwnWords);
        Assert.Empty(injector.Refused);
    }

    // The #908 cases and the layouts not captured: whatever the box reads, words go only into one proved empty. The walk
    // has gone by then (it only moves the selection), so the answer is unconfirmed, with no word and no Enter typed.
    [Theory]
    [InlineData("a draft that reads as the placeholder", "❯ Type your answer...", 21, null)]
    [InlineData("one space typed", "❯", 3, null)]
    [InlineData("a local draft", "❯ a local draft", 15, null)]
    [InlineData("no cursor read", "❯ Type your answer...", -1, null)]
    [InlineData("the 1.0.105 rail box", "┃ Type your answer...", 2, "rail")]
    public async Task An_Other_answer_is_never_typed_into_a_box_not_proved_empty(string what, string box, int caret, string? layout)
    {
        TakesOther(box, caret);
        if (caret < 0) { injector.Cursor = () => null; }
        if (layout == "rail")
        {
            var opened = false;
            injector.OnInject = () => opened = true;
            injector.Screen = () => opened ? [.. OtherScreen(open: true), "╻▄▄▄", box, "╹▀▀▀"] : OtherScreen(open: false);
        }
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = new { other = OwnWords } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.True(result.GetProperty("outcome").GetString() == "unconfirmed", what);
        Assert.Contains("finish it at the machine", result.GetProperty("reason").GetString());
        // Only the walk went, and the words were not even offered to the worker: refused by the host on what it read.
        var only = Assert.Single(injector.Plans).Plan;
        Assert.DoesNotContain(only.Sends, s => s.Enter || s.Text.Contains(OwnWords, StringComparison.Ordinal));
        Assert.Empty(injector.Refused);
    }

    // A form left part answered is resumed or reset with an Esc (#1123). That recovery knows the form's fields, not this
    // box: with it switched on, a stopped Other answer still gets nothing more typed, and no Esc.
    [Fact]
    public async Task An_Other_answer_stopped_at_its_box_is_never_resumed_or_reset_as_a_part_answered_form()
    {
        Serve(Answerer(resume: true, resumeWait: TimeSpan.FromMilliseconds(600)));
        TakesOther("❯ a local draft", 15);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = new { other = OwnWords } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Single(injector.Attempts);
        Assert.DoesNotContain(injector.Attempts, p => p.Sends.Any(s => s.Text == KeyPlan.Escape));
    }

    [Fact]
    public async Task An_Other_answer_whose_words_do_not_show_as_typed_gets_no_Enter()
    {
        // The box shows more than the words (they landed beside something): not exactly them.
        TakesOther(shows: w => $"❯ {w} too");
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = new { other = OwnWords } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Equal(2, injector.Plans.Count);
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Enter));
        // The Enter was not even offered to the worker: the host waited for the words to show, and they did not.
        Assert.Empty(injector.Refused);
    }

    [Fact]
    public async Task An_Other_answer_is_refused_with_nothing_typed_when_the_form_is_not_on_screen()
    {
        injector.Screen = () => ["> something else"];
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = new { other = OwnWords } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("refused", result.GetProperty("outcome").GetString());
        Assert.Empty(injector.Plans);
    }

    // The walk is held to the form as the host read it: a replacement prompt, or anything drawn under the form, between that
    // read and the worker's attach stops it before its first key.
    [Theory]
    [InlineData("another question")]
    [InlineData("a row under the form")]
    public async Task An_Other_answer_whose_form_changes_before_the_walk_gets_no_key(string change)
    {
        TakesOther();
        injector.Holding = _ =>
        {
            injector.Holding = null;
            var changed = change == "another question" ? Framed("Which two?", ["pick"], 0, ["  ❯ a", "    b", "    c", "    Other (type your answer)"]) : [.. OtherScreen(open: false), "  ❯ 1. Yes"];
            injector.Screen = () => changed;
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = new { other = OwnWords } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("refused", result.GetProperty("outcome").GetString());
        Assert.Empty(injector.Plans);
        Assert.Single(injector.Refused);
    }

    // Copilot's box draws cut-short words with a closing "…": words that end in one are refused before the walk.
    [Fact]
    public async Task An_Other_answer_ending_in_an_ellipsis_is_refused_with_nothing_typed()
    {
        TakesOther();
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = new { other = "dark…" } }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("refused", result.GetProperty("outcome").GetString());
        Assert.Contains("cannot end in", result.GetProperty("reason").GetString());
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task An_option_of_a_lone_list_drawn_with_its_Other_row_is_still_answered()
    {
        injector.Screen = () => OtherScreen(open: false);
        injector.OnInject = () => { if (HasEnterOnly(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = "b" }, Guid.NewGuid().ToString(), question: "q1");

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(1, injector.Plans.Sum(p => p.Plan.Sends.Count(s => s.Enter)));
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text.Contains("Other", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_list_that_repaints_before_it_takes_its_Enter_is_not_taken_for_the_field_the_words_go_to()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        // A busy CLI moves the caret at once, and takes the Enter that commits the option well
        // after. The text field it then shows has a hint reading like the words: counted while
        // the list was still up, the hint alone would pass for the words, and their Enter go
        // before they were drawn.
        await AskFormAsync();
        var fieldAt = DateTime.MaxValue;
        var drawAt = DateTime.MaxValue;
        injector.Shows = $"❯ {Feedback}";
        injector.Screen = () => FormScreen(clock.GetUtcNow().UtcDateTime >= fieldAt, clock.GetUtcNow().UtcDateTime >= drawAt, moved: Moved(), hint: $"e.g. {Feedback}");
        injector.OnInject = () =>
        {
            var plan = injector.Plans[^1].Plan;
            if (fieldAt == DateTime.MaxValue && plan.Sends.Any(s => s.Enter)) { fieldAt = clock.GetUtcNow().UtcDateTime.AddMilliseconds(300); }
            if (plan.Sends.Any(s => s.Text == Feedback)) { drawAt = clock.GetUtcNow().UtcDateTime.AddMilliseconds(400); }
            if (Submits(plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
        Assert.True(injector.At[^1] >= injector.SeenAt, $"Enter at {injector.At[^1]:O}, words seen at {injector.SeenAt:O}");
    }

    [Fact]
    public async Task Words_are_not_typed_when_the_field_they_go_to_never_shows()
    {
        // The option's keys and its Enter went, and the screen never moved on: whatever it is
        // showing, the words are not for it.
        await AskFormAsync();
        injector.Screen = () => FormScreen(field: false, words: false);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("did not show", result.GetProperty("reason").GetString());
        Assert.Equal(2, injector.Plans.Count);
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
    }

    [Fact]
    public async Task Words_the_screen_could_never_show_are_refused_before_anything_is_typed()
    {
        // Only line drawing: nothing of it is looked for on screen, so its Enter could never go.
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b", feedback = "────" }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("line-drawing", reason);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task An_answer_typed_into_the_prompt_that_the_session_never_records_is_typed_not_delivered_with_one_Enter_and_no_more()
    {
        // The words show, their Enter goes, and the CLI keeps the form on screen: it took the
        // Enter as a new line, as the owner's did.
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("may not have been submitted", result.GetProperty("reason").GetString());
        Assert.Equal(4, injector.Plans.Count);
        Assert.Equal(2, injector.Plans.Sum(p => p.Plan.Sends.Count(s => s.Enter)));
    }

    [Fact]
    public async Task Words_that_never_show_on_the_screen_are_left_unsubmitted_with_nothing_after_them_pressed()
    {
        // The CLI never draws the words: whatever state it is in, an Enter now could go anywhere.
        await AskFormAsync();
        injector.Screen = () => FormScreen(Picked(), words: false, moved: Moved());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("not submitted", result.GetProperty("reason").GetString());
        Assert.Contains("finish it at the machine", result.GetProperty("reason").GetString());
        Assert.Contains("only the form's first 1 of 2 fields were answered (\"pick\"); \"Feedback (optional)\" was typed into but not submitted", result.GetProperty("reason").GetString());
        // The option list's keys, its Enter and the words went; no Enter after the words, ever.
        Assert.Equal(3, injector.Plans.Count);
        Assert.Equal((Feedback, false), (injector.Plans[^1].Plan.Sends[^1].Text, injector.Plans[^1].Plan.Sends[^1].Enter));
        Assert.Equal(1, injector.Plans.Sum(p => p.Plan.Sends.Count(s => s.Enter)));
    }

    // #1093, the owner's case on a real machine: the form's fields were typed, the words never
    // showed within the wait, so the last Enter was held and the answer left unconfirmed, with
    // the form part answered. Sent again under a new request (the phone had reloaded), it is
    // never typed again, and is neither delivered nor refused until the session records it.
    [Fact]
    public async Task An_identical_retry_of_a_two_field_answer_whose_Enter_was_held_types_nothing_and_turns_delivered_once_recorded()
    {
        await AskFormAsync();
        injector.Screen = () => FormScreen(Picked(), words: false, moved: Moved());
        var ch = await OpenAsync();

        var first = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());
        Assert.Equal(("unconfirmed", "typed"), (first.GetProperty("outcome").GetString(), Stage(first)));
        Assert.Contains("only the form's first 1 of 2 fields were answered", first.GetProperty("reason").GetString());
        var typed = injector.Plans.Count;

        foreach (var _ in new[] { 1, 2, 3 })
        {
            var retry = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());
            Assert.Equal(("unconfirmed", "typed", DeliveryReasons.AnswerNotConfirmed), (retry.GetProperty("outcome").GetString(), Stage(retry), retry.GetProperty("reason").GetString()));
        }
        Assert.Equal(typed, injector.Plans.Count);

        Fixture.Append(events, Recorded("q2", FormAnswer));
        var recorded = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());
        Assert.Equal("delivered", recorded.GetProperty("outcome").GetString());
        Assert.Equal(typed, injector.Plans.Count);
    }

    [Fact]
    public async Task An_identical_retry_of_a_one_field_answer_whose_Enter_was_held_types_nothing_and_turns_delivered_once_recorded()
    {
        await AskDataAsync();
        injector.Screen = () => DataScreen("", injector.Plans.Count > 0 ? "ae" : null);
        var ch = await OpenAsync();

        var first = await AnswerResultAsync(ch, new { data = "ae" }, Guid.NewGuid().ToString());
        Assert.Equal(("unconfirmed", "typed"), (first.GetProperty("outcome").GetString(), Stage(first)));
        var typed = injector.Plans.Count;

        var retry = await AnswerResultAsync(ch, new { data = "ae" }, Guid.NewGuid().ToString());
        Assert.Equal(("unconfirmed", "typed", DeliveryReasons.AnswerNotConfirmed), (retry.GetProperty("outcome").GetString(), Stage(retry), retry.GetProperty("reason").GetString()));
        Assert.Equal(typed, injector.Plans.Count);

        Fixture.Append(events, Recorded("q2", new { data = "ae" }));
        Assert.Equal("delivered", (await AnswerResultAsync(ch, new { data = "ae" }, Guid.NewGuid().ToString())).GetProperty("outcome").GetString());
        Assert.Equal(typed, injector.Plans.Count);
    }

    [Fact]
    public async Task An_answer_given_at_the_machine_while_the_words_wait_to_show_gets_no_Enter_from_the_host()
    {
        // The person answers at the terminal in the moment the host waits for the words: the
        // Enter it was about to press would go to whatever the session shows next.
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () =>
        {
            if (injector.Plans[^1].Plan.Sends.Any(s => s.Text == Feedback))
            {
                Fixture.Append(events, Recorded("q2", new { pick = "c" }), Copilot.ToolDone("q2", second++));
            }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "recorded"), (result.GetProperty("outcome").GetString(), Stage(result)));
        // Nothing after the words.
        Assert.Contains(injector.Plans[^1].Plan.Sends, s => s.Text == Feedback);
    }
    }

    // ---- every key held to the screen it was planned on (sec-510) ----

    // A CLI drawing a form one field at a time, as the keys typed so far leave it: the field it is
    // on (one per Enter it has taken) and what has been typed into that field. An Enter is taken
    // lag after it went; nothing after it is drawn before then.
    List<string> FieldsScreen(string[] names, TimeSpan lag = default, string message = "Tell me", string[]? labels = null, int wrap = 0, bool marked = false)
    {
        var field = 0;
        var typed = "";
        var now = injector.Time.GetUtcNow().UtcDateTime;
        lock (injector.Plans)
        {
            for (var i = 0; i < injector.Plans.Count; i++)
            {
                foreach (var send in injector.Plans[i].Plan.Sends)
                {
                    typed += send.Text;
                    if (!send.Enter) { continue; }
                    if (injector.At[i] + lag > now) { return Rows(); }
                    (field, typed) = (field + 1, "");
                }
            }
        }
        return Rows();
        List<string> Rows() => field >= names.Length ? ["(sent)"] : Framed(message, labels ?? names, field, [$"Field: {names[field]}", .. Input(typed.Length == 0 && prefills.TryGetValue(names[field], out var opened) ? opened : typed)], wrap, marked, colon: !boxes.Contains(names[field]));
    }

    // The fields of the question asked that Copilot draws as a text or number box, headed
    // without a colon (`Fxn`, `Lxn`); read from its schema as the CLI reads it (`tle`).
    readonly HashSet<string> boxes = new(StringComparer.Ordinal);

    // The boxes that open with their default typed in (#662), as the box draws it.
    readonly Dictionary<string, string> prefills = new(StringComparer.Ordinal);

    void Boxes(object properties)
    {
        foreach (var p in JsonSerializer.SerializeToElement(properties).EnumerateObject())
        {
            var type = p.Value.TryGetProperty("type", out var t) ? t.GetString() : null;
            var listed = p.Value.TryGetProperty("enum", out _) || p.Value.TryGetProperty("oneOf", out _);
            if (type is "number" or "integer" || (type is "string" or null && !listed))
            {
                boxes.Add(p.Name);
                if (p.Value.TryGetProperty("default", out var d)) { prefills[p.Name] = d.ValueKind == JsonValueKind.String ? d.GetString()! : d.GetRawText(); }
            }
        }
    }

    int Enters() { lock (injector.Plans) { return injector.Plans.Sum(p => p.Plan.Sends.Count(s => s.Enter)); } }

    // q1 answered and done, then a form of these fields asked as q2, recorded once every field
    // has taken its Enter.
    async Task AskFieldsAsync(object properties, int fields, object answer, string message = "Tell me")
    {
        Boxes(properties);
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++),
            Copilot.ToolStart("q2", "ask_user", new { message, requestedSchema = new { properties } }, second++));
        await source.RefreshAsync();
        injector.OnInject = () => { if (Enters() == fields) { Fixture.Append(events, Recorded("q2", answer)); } };
    }

    static bool HeldTo(KeyPlan plan, string text) => plan.Sends[0].Expect is { } rows && rows.Any(r => r.Text.Contains(text, StringComparison.Ordinal));

    public sealed partial class Early : AnswerFlowTests
    {
    [Fact]
    public async Task A_permission_prompt_opening_after_the_words_show_gets_no_Enter_and_the_answer_is_typed_not_recorded()
    {
        // The words show, and in the moment before their Enter a permission prompt opens over the
        // form: Enter would pick what it highlights. Held to the rows that showed the words, the
        // Enter is refused by the worker in the same attach (#173, sec-510).
        await AskFormAsync();
        var prompted = false;
        injector.Screen = () =>
        {
            if (prompted) { return ["Allow Copilot to run this command?", "  ❯ 1. Yes", "    2. No"]; }
            var rows = FormScreen(Picked(), WordsTyped(), moved: Moved());
            if (WordsTyped()) { prompted = true; }
            return rows;
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("screen changed", result.GetProperty("reason").GetString());
        Assert.True(HasEnterOnly(Assert.Single(injector.Refused)));
        // Nothing went after the words.
        Assert.Contains(injector.Plans[^1].Plan.Sends, s => s.Text == Feedback);
    }
    }

    // Each of the form's four writes in turn: the list's keys, its Enter, the words, their Enter.
    public static TheoryData<int> FormWrites => [0, 1, 2, 3];

    public sealed partial class Early : AnswerFlowTests
    {
    [Theory]
    [MemberData(nameof(FormWrites))]
    public async Task A_permission_prompt_in_rows_the_console_gains_after_the_last_read_gets_none_of_the_write_held_above_it(int write)
    {
        // The window grows after the host has read it (OffForm passed), and a permission prompt
        // is drawn in the rows it gained, every row read before unchanged, before the transcript
        // says so. Held to those rows alone, the write went, and the Enter that commits a field
        // picked what the prompt highlights (#510 review, Copilot 4478363609).
        await AskFormAsync();
        var grown = false;
        injector.Screen = () => grown ? [.. FormScreen(Picked(), WordsTyped(), moved: Moved()), .. PermissionPrompt] : FormScreen(Picked(), WordsTyped(), moved: Moved());
        injector.Holding = plan => { if (injector.Attempts.Count == write + 1) { grown = true; } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(write == 0 ? "refused" : "unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Contains("screen changed", result.GetProperty("reason").GetString());
        Assert.Same(injector.Attempts[write], Assert.Single(injector.Refused));
        Assert.Equal(write, injector.Plans.Count);
    }

    [Theory]
    [MemberData(nameof(FormWrites))]
    public async Task A_permission_prompt_drawn_below_the_form_once_a_write_has_gone_gets_none_of_the_next(int write)
    {
        // The same prompt drawn just after one of the writes went: the host's own read before the
        // next write sees it below the form (CopilotFormScreen), and nothing more is attempted.
        await using var clock = new PollClock();
        // Rechecks and the last write's missing-answer wait must not spend the channel's real-time budget.
        Serve(Answerer(time: clock));
        var started = clock.GetTimestamp();
        await AskFormAsync();
        var grown = false;
        injector.Screen = () => grown ? [.. FormScreen(Picked(), WordsTyped(), moved: Moved()), .. PermissionPrompt] : FormScreen(Picked(), WordsTyped(), moved: Moved());
        injector.Sent = (plan, i) => { if (injector.Attempts.Count == write + 1 && i == plan.Sends.Count - 1) { grown = true; } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Equal(write + 1, injector.Attempts.Count);
        Assert.Equal(write + 1, injector.Plans.Count);
        Assert.True(clock.GetElapsedTime(started) >= TimeSpan.FromSeconds(2),
            "The form recheck or missing-answer confirmation must exhaust the service's clock, not the channel's wall-clock budget.");
    }

    [Fact]
    public async Task Two_option_lists_then_words_each_go_held_to_the_field_they_were_planned_for()
    {
        // The shape of the owner's form (#467): two lists, then text.
        var answer = new { first = "b", second = "c", feedback = Feedback };
        string[] names = ["first", "second", "feedback"];
        await AskFieldsAsync(new
        {
            first = new { type = "string", @enum = new[] { "a", "b", "c" } },
            second = new { type = "string", @enum = new[] { "a", "b", "c" } },
            feedback = new { type = "string" },
        }, 3, answer);
        injector.Screen = () => FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Empty(injector.Refused);
        var plans = injector.Plans.Select(p => p.Plan).ToList();
        Assert.True(HeldTo(plans[0], "Field: first"));
        var words = plans.FindIndex(p => p.Sends.Any(s => s.Text == Feedback));
        Assert.True(HeldTo(plans[words], "Field: feedback"));
        // The commit before the words, and the words' own Enter, each alone.
        Assert.True(HasEnterOnly(plans[words - 1]));
        Assert.True(HasEnterOnly(plans[words + 1]) && HeldTo(plans[words + 1], Feedback));
        Assert.Equal(words + 2, plans.Count);
    }

    [Fact]
    public async Task The_second_of_two_text_fields_waits_for_the_form_to_move_on_before_its_words_go()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        // A busy CLI takes the first field's Enter a while after it went: read at once, the screen
        // still shows the first field, and the second field's words would be held to it.
        var answer = new { one = "first words to type", two = "second words to type" };
        string[] names = ["one", "two"];
        await AskFieldsAsync(new { one = new { type = "string" }, two = new { type = "string" } }, 2, answer);
        injector.Screen = () => FieldsScreen(names, TimeSpan.FromMilliseconds(300));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        var plans = injector.Plans.Select(p => p.Plan).ToList();
        Assert.Equal(4, plans.Count);
        Assert.True(HeldTo(plans[0], "Field: one"));
        Assert.True(HeldTo(plans[2], "Field: two"));
        Assert.True(HasEnterOnly(plans[1]) && HasEnterOnly(plans[3]));
    }

    [Fact]
    public async Task A_claimed_Copilot_form_is_listed_at_the_machine_without_stopping_its_remaining_fields()
    {
        await source.DisposeAsync();
        var attempts = new AttemptLedger(Path.Combine(f.Root, "profile", "answer-attempts.json"));
        source = new SessionSource(f.Options(), f.Processes, answerAttempted: attempts.IsClaimed);
        await source.RefreshAsync();
        Serve(new AnswerService(source, f.Processes, probe, new NoGuard(), injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome,
            PlatformSupported = true,
            ConfirmTimeout = TimeSpan.FromSeconds(2),
            PollInterval = TimeSpan.FromMilliseconds(25),
            AttemptLedger = attempts,
        }));
        var answer = new { one = "first words", two = "second words" };
        await AskFieldsAsync(new { one = new { type = "string" }, two = new { type = "string" } }, 2, answer);
        injector.Screen = () => FieldsScreen(["one", "two"]);
        var record = injector.OnInject;
        var sawClaim = false;
        injector.OnInject = () =>
        {
            record?.Invoke();
            if (!sawClaim)
            {
                source.RefreshAsync().GetAwaiter().GetResult();
                sawClaim = source.Get(Id)!.Question!.AnswerAtMachine == true;
            }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.True(sawClaim);
        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(4, injector.Plans.Count);
    }

    // #1159 slice 0, Trust's condition 6: an answer's words are kept across a restart only in the
    // private file, and only while the answer is unconfirmed. A canary answer driven through every
    // turn (unconfirmed, a different answer refused, a delete that fails, a read that settles it,
    // a restart) is found in no log line, reply, listing, exception, ledger or other file.
    [Fact]
    public async Task An_unconfirmed_answer_s_words_are_held_only_in_the_private_file_and_nowhere_else_whatever_happens_to_it()
    {
        const string Canary = "canary-7f3a1c55-kept-words";
        var profile = Path.Combine(f.Root, "profile");
        var words = Path.Combine(profile, AnswerWords.FolderName, AnswerWords.FileName);
        void Log(string m) { lock (logged) { logged.Add(m); } }
        AttemptLedger Ledger() => new(Path.Combine(profile, "answer-attempts.json"), TimeProvider.System, Log, expire: false);
        AnswerService Host(AttemptLedger attempts) => new(source, f.Processes, probe, new NoGuard(), injector, new AnswerOptions
        {
            CopilotHome = f.CopilotHome,
            PlatformSupported = true,
            ConfirmTimeout = TimeSpan.FromSeconds(2),
            PollInterval = TimeSpan.FromMilliseconds(25),
            AttemptLedger = attempts,
        }, Log);
        var attempts = Ledger();
        Serve(Host(attempts));
        var answer = new { one = Canary, two = "yes" };
        // What an unkeyed hash of this answer would be, in every form a file could hold it.
        var plain = AnswerDigest.Of(new AnswerRequest { Id = Id, Question = "q2", Request = Guid.NewGuid().ToString(), Fields = JsonSerializer.SerializeToElement(answer).EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()) });
        await AskFieldsAsync(new { one = new { type = "string" }, two = new { type = "string" } }, 2, answer);
        // The session records nothing: the answer is left unconfirmed.
        injector.OnInject = null;
        injector.Screen = () => FieldsScreen(["one", "two"]);
        var replies = new List<string>();
        async Task<string> Send(object fields, string request)
        {
            var ch = await OpenAsync();
            var result = await AnswerResultAsync(ch, fields, request);
            replies.Add(result.GetRawText());
            replies.Add((await ch.RequestAsync(Ops.SessionsList, new { })).GetRawText());
            replies.Add((await ch.RequestAsync(Ops.SessionGet, new { id = Id })).GetRawText());
            return result.GetProperty("outcome").GetString()!;
        }
        // Every file the host writes but the words file itself; and no file, that one included, with
        // a plain hash of the answer anyone could check a guess against.
        void NowhereElse()
        {
            foreach (var file in Directory.EnumerateFiles(profile, "*", SearchOption.AllDirectories))
            {
                var bytes = File.ReadAllBytes(file);
                var text = System.Text.Encoding.UTF8.GetString(bytes);
                if (file != words) { Assert.DoesNotContain(Canary, text); }
                Assert.DoesNotContain(Convert.ToBase64String(plain), text);
                Assert.DoesNotContain(JsonSerializer.Serialize(Convert.ToBase64String(plain))[1..^1], text);
                Assert.DoesNotContain(Convert.ToHexString(plain), text, StringComparison.OrdinalIgnoreCase);
                Assert.True(bytes.AsSpan().IndexOf(plain) < 0);
            }
        }
        var request = Guid.NewGuid().ToString();

        Assert.Equal("unconfirmed", await Send(answer, request));
        Assert.Contains(Canary, File.ReadAllText(words));
        NowhereElse();
        Assert.Equal("refused", await Send(new { one = Canary + " again", two = "x" }, Guid.NewGuid().ToString()));
        NowhereElse();

        // Its record turns up; read again, it settles delivered, and the delete of its words fails.
        attempts.WordsStore.Failing = () => new IOException(Canary);
        Fixture.Append(events, Recorded("q2", answer));
        Assert.Equal("delivered", await Send(answer, request));
        Assert.False(attempts.HoldsWords(Guid.Parse(request)));
        NowhereElse();

        // Started again, the words left behind go before anything else is done.
        attempts.WordsStore.Failing = null;
        Serve(Host(Ledger()));
        Assert.Equal("delivered", await Send(answer, Guid.NewGuid().ToString()));
        Assert.False(File.Exists(words));
        NowhereElse();

        lock (logged) { Assert.DoesNotContain(logged, l => l.Contains(Canary, StringComparison.Ordinal)); }
        Assert.DoesNotContain(replies, r => r.Contains(Canary, StringComparison.Ordinal));
        Assert.Equal(4, injector.Plans.Count);
    }

    [Fact]
    public async Task A_list_after_words_goes_on_its_own_held_to_the_list_never_with_the_words_Enter()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        var answer = new { note = Feedback, pick = "c" };
        string[] names = ["note", "pick"];
        await AskFieldsAsync(new { note = new { type = "string" }, pick = new { type = "string", @enum = new[] { "a", "b", "c" } } }, 2, answer);
        injector.Screen = () => FieldsScreen(names, TimeSpan.FromMilliseconds(200));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        var plans = injector.Plans.Select(p => p.Plan).ToList();
        // The words, their Enter, then the list's keys and its own Enter, each a write of its own.
        Assert.Equal(4, plans.Count);
        Assert.True(HasEnterOnly(plans[1]));
        Assert.DoesNotContain(plans[2].Sends, s => s.Text == Feedback || s.Enter);
        Assert.True(HeldTo(plans[2], "Field: pick"));
        Assert.True(HasEnterOnly(plans[3]));
    }

    [Fact]
    public async Task A_question_answered_at_the_machine_while_the_words_wait_for_the_typing_slot_gets_none_of_them()
    {
        // Answered while the host waited for the injector: the worker asks again once it holds
        // the slot (KeyPlan.Proceed), and types nothing.
        await AskFormAsync();
        DrawsWords();
        injector.Holding = plan =>
        {
            if (plan.Sends.Any(s => s.Text == Feedback))
            {
                Fixture.Append(events, Recorded("q2", new { pick = "c" }), Copilot.ToolDone("q2", second++));
            }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Contains(injector.Refused, p => p.Sends.Any(s => s.Text == Feedback));
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
    }

    [Fact]
    public async Task A_kept_default_between_a_list_and_words_is_its_own_held_Enter_and_nothing_is_typed_into_it()
    {
        // #700's rule (a pre-filled default is kept by its Enter alone) inside #510's per-field
        // writes: the default's Enter is a field of its own, held to that field, and its 3 is
        // never typed (it would be 33).
        var answer = new { pick = "b", days = 3, note = Feedback };
        string[] names = ["pick", "days", "note"];
        await AskFieldsAsync(new
        {
            pick = new { type = "string", @enum = new[] { "a", "b", "c" } },
            days = new { type = "integer", @default = 3 },
            note = new { type = "string" },
        }, 3, answer);
        injector.Screen = () => FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        var plans = injector.Plans.Select(p => p.Plan).ToList();
        Assert.Equal(5, plans.Count);
        Assert.True(HasEnterOnly(plans[2]) && HeldTo(plans[2], "Field: days"));
        Assert.True(HeldTo(plans[3], "Field: note"));
        Assert.DoesNotContain(plans, p => p.Sends.Any(s => s.Text.Contains('3')));
    }

    [Theory]
    // No words at all: two lists, or a list and a kept default (#700). More than one Enter, so
    // still field by field, each held to its field and asked again (sec-510 re-review).
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permission_prompt_opening_after_the_first_field_of_a_form_without_words_gets_nothing_more(bool keptDefault)
    {
        object answer = keptDefault ? new { first = "b", days = 3 } : new { first = "b", second = "c" };
        string[] names = keptDefault ? ["first", "days"] : ["first", "second"];
        await AskFieldsAsync(keptDefault
            ? new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, days = new { type = "integer", @default = 3 } }
            : new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } },
            2, answer);
        var prompt = false;
        injector.OnInject = () =>
        {
            if (prompt || Enters() != 1) { return; }
            prompt = true;
            Fixture.Append(events, Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, second++, "helper"),
                Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], second++));
        };
        injector.Screen = () => prompt ? ["Allow Copilot to run this command?", "  ❯ 1. Yes", "    2. No"] : FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        // The first list's keys, then its Enter alone; nothing after it.
        Assert.Equal(1, Enters());
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
    }

    [Fact]
    public async Task A_form_without_words_is_not_typed_at_all_into_a_screen_the_host_cannot_read()
    {
        var answer = new { first = "b", second = "c" };
        await AskFieldsAsync(new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } }, 2, answer);
        injector.Screen = () => null;
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("could not read the session's screen", reason);
        Assert.Empty(injector.Attempts);
    }
    }

    // ---- a single field, held to the form like any other (#510 review) ----

    public sealed partial class Early : AnswerFlowTests
    {
    [Theory]
    // What is inside the form reading like a permission prompt's row is the form's own: an
    // option labelled "1. Yes", or the words "1. Yes" typed into a field.
    [InlineData("option")]
    [InlineData("words")]
    public async Task A_form_that_shows_1_Yes_as_its_own_content_is_not_taken_for_a_permission_prompt(string what)
    {
        var option = what == "option";
        object answer = option ? new { pick = "2. No", note = "fine" } : new { pick = "a", note = "1. Yes" };
        string[] names = ["pick", "note"];
        await AskFieldsAsync(new { pick = new { type = "string", @enum = option ? new[] { "1. Yes", "2. No" } : new[] { "a", "b" } }, note = new { type = "string" } }, 2, answer);
        injector.Screen = () => option && Enters() == 0
            ? Framed("Tell me", names, 0, ["Field: pick", Moved() ? "    1. Yes" : "  \u276F 1. Yes", Moved() ? "  \u276F 2. No" : "    2. No"])
            : FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, Enters());
    }

    [Theory]
    // The whole question is read under the heading, however many rows it takes: lines of its
    // own, or one line wrapped, over one field or a tab bar.
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task A_question_drawn_over_several_rows_is_read_whole_before_the_fields(int fields, bool newline)
    {
        var message = newline ? "First line of the question\nand its second line" : "This question is long enough that the console wraps it onto more rows";
        string[] names = fields == 1 ? ["first"] : ["first", "second"];
        object answer = fields == 1 ? new { first = "b" } : new { first = "b", second = "c" };
        await AskFieldsAsync(fields == 1
            ? new { first = new { type = "string", @enum = new[] { "a", "b", "c" } } }
            : new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } },
            fields, answer, message);
        injector.Screen = () => FieldsScreen(names, message: message, wrap: newline ? 0 : 24);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(fields, Enters());
    }

    [Theory]
    // A title with brackets of its own, in the tab bar plain or with the field being answered
    // in the bar's brackets.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_tab_bar_naming_a_title_with_brackets_is_read_as_this_forms(bool marked)
    {
        var answer = new { first = "b", second = "c" };
        await AskFieldsAsync(new
        {
            first = new { type = "string", title = "Pick [optional]", @enum = new[] { "a", "b", "c" } },
            second = new { type = "string", @enum = new[] { "a", "b", "c" } },
        }, 2, answer);
        injector.Screen = () => FieldsScreen(["first", "second"], labels: ["Pick [optional]", "second"], marked: marked);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, Enters());
    }

    [Fact]
    public async Task A_form_with_two_fields_of_the_same_heading_between_its_first_and_last_is_refused_for_the_machine()
    {
        // The two "Note" fields read the same on screen: same heading, and both show "tab next"
        // and "shift+tab prev". A repaint while the CLI still showed the first would pass for
        // the second, and the second's words go into the first. Listed for the machine too, so
        // no client offers what is refused (#510 review, Trust on 8335427d).
        var answer = new { first = "b", one = "for the first note", two = "for the second note", last = "c" };
        string[] names = ["first", "one", "two", "last"];
        await AskFieldsAsync(new
        {
            first = new { type = "string", @enum = new[] { "a", "b", "c" } },
            one = new { type = "string", title = "Note" },
            two = new { type = "string", title = "Note" },
            last = new { type = "string", @enum = new[] { "a", "b", "c" } },
        }, 4, answer);
        injector.Screen = () => FieldsScreen(names, labels: ["first", "Note", "Note", "last"]);
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal(("refused", "this Copilot prompt can only be answered at the machine"), (outcome, reason));
        Assert.True(source.Get(Id)?.Question is { Id: "q2", AnswerAtMachine: true });
        Assert.Empty(injector.Attempts);
    }

    [Theory]
    // Fields of the same heading the tab hints do tell apart (the first and the last, or the
    // first and one between): answered as usual.
    [InlineData("first-and-last")]
    [InlineData("first-and-between")]
    public async Task Headings_the_screen_tells_apart_are_answered(string form)
    {
        var three = form == "first-and-between";
        object answer = three ? new { one = "b", two = "c", last = "a" } : new { one = "b", two = "c" };
        string[] names = three ? ["one", "two", "last"] : ["one", "two"];
        string[] labels = three ? ["Pick", "Pick", "last"] : ["Pick", "Pick"];
        var list = new { type = "string", title = "Pick", @enum = new[] { "a", "b", "c" } };
        await AskFieldsAsync(three
            ? new { one = list, two = list, last = new { type = "string", title = "last", @enum = new[] { "a", "b", "c" } } }
            : new { one = list, two = list }, names.Length, answer);
        injector.Screen = () => FieldsScreen(names, labels: labels);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(names.Length, Enters());
    }

    [Fact]
    public async Task A_question_with_no_form_schema_is_refused_for_the_machine_with_nothing_typed()
    {
        // How the CLI draws an ask_user with no requestedSchema cannot be told from its code, so
        // there is no form to hold the keys to; the listing says so (answerAtMachine), and the
        // answer is refused as one for the machine (Copilot 5784910042).
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++),
            Copilot.ToolStart("q2", "ask_user", new { message = "What should I call it?" }, second++));
        await source.RefreshAsync();
        injector.Screen = () => Framed("What should I call it?", ["answer"], 0, ["\u2502  \u2502"]);
        var ch = await OpenAsync();

        var response = await ch.RequestAsync(Ops.SessionAnswer, new { id = Id, question = "q2", request = Guid.NewGuid().ToString(), text = "Bridge" });

        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        var result = response.GetProperty("result");
        Assert.Equal("refused", result.GetProperty("outcome").GetString());
        Assert.Equal("this Copilot prompt can only be answered at the machine", result.GetProperty("reason").GetString());
        Assert.True(source.Get(Id)?.Question is { Id: "q2", AnswerAtMachine: true });
        Assert.Empty(injector.Attempts);
    }

    [Theory]
    // The position hints are read from the hints row alone: the question, or the words typed
    // into a field, may say "tab next" or "shift+tab prev" too (#510 review).
    [InlineData("question")]
    [InlineData("answer")]
    public async Task Tab_hints_in_the_question_or_the_answer_do_not_move_the_field_the_form_is_taken_to_be_at(string where)
    {
        var question = where == "question";
        object answer = question ? new { first = "b", second = "c" } : new { one = "go back with shift+tab prev", two = "then tab next" };
        string[] names = question ? ["first", "second"] : ["one", "two"];
        var message = question ? "Use tab next or shift+tab prev to move" : "Tell me";
        await AskFieldsAsync(question
            ? new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } }
            : new { one = new { type = "string" }, two = new { type = "string" } },
            2, answer, message);
        injector.Screen = () => FieldsScreen(names, message: message);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, Enters());
    }

    [Fact]
    public async Task A_single_list_is_not_typed_at_all_into_a_screen_the_host_cannot_read()
    {
        injector.Screen = () => null;
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("refused", outcome);
        Assert.Contains("could not read the session's screen", reason);
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task A_permission_prompt_that_opens_before_a_single_lists_Enter_gets_no_Enter()
    {
        // The most common answer: one list. Its walk goes held to the form; a prompt opening
        // before its Enter, its transcript entry not written yet, gets nothing more.
        injector.Screen = () => injector.Plans.Count > 0 ? PermissionPrompt : WhichOne;
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = "b" }, Guid.NewGuid().ToString(), "q1");

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("permission prompt", result.GetProperty("reason").GetString());
        Assert.Equal(0, Enters());
        var walk = Assert.Single(injector.Plans).Plan;
        Assert.True(HeldTo(walk, "pick:"));
    }

    [Theory]
    // Not this question's form: an MCP server's elicitation with a field of the same name, the
    // same heading over another question, or a permission prompt drawn inside a box's sides.
    [InlineData("mcp")]
    [InlineData("question")]
    [InlineData("boxed")]
    public async Task A_single_list_is_typed_only_into_this_questions_own_form(string shows)
    {
        injector.Screen = () => shows switch
        {
            "mcp" => [.. WhichOne.Select(r => r.Replace("Copilot needs information.", "github needs information."))],
            "question" => [.. WhichOne.Select(r => r.Replace("Which one?", "Which branch?"))],
            _ => ["\u256D\u2500\u2500\u2500\u2500\u256E", "\u2502 Allow Copilot to run this command? \u2502", "\u2502 \u276F 1. Yes \u2502", "\u2502   2. No (Esc) \u2502", "\u2570\u2500\u2500\u2500\u2500\u256F", .. WhichOne],
        };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("refused", outcome);
        Assert.Contains(shows == "boxed" ? "permission prompt" : "no longer showed the question's form", reason);
        Assert.Empty(injector.Attempts);
    }
    }

    // The answer-attempt line the answer logged (CopilotAnswerTrace).
    async Task<string> AttemptLineAsync()
    {
        static bool Mine(string m) => m.StartsWith("answer-attempt v=1 ", StringComparison.Ordinal);
        await Wait.UntilAsync(() => { lock (logged) { return logged.Any(Mine); } }, "the answer-attempt line", Patience);
        lock (logged) { return Assert.Single(logged, Mine); }
    }

    public sealed partial class Early : AnswerFlowTests
    {
    [Theory]
    // Copilot CLI 1.0.105 breaks a question's line wherever Unicode line breaking allows: after a
    // hyphen, as the question refused all morning was (#1123), inside a word too long for its
    // row (#848), or between two wide characters. The form, steady on screen, is still this
    // question's.
    [InlineData("ag-test-ops", "ag-\ntest-ops")]
    [InlineData("agentbridgetestoperations", "agentbridgetes\ntoperations")]
    [InlineData("\u30C6\u30B9\u30C8\u7528\u30E1\u30FC\u30EB", "\u30C6\u30B9\u30C8\u7528\n\u30E1\u30FC\u30EB")]
    public async Task A_three_field_form_whose_question_wraps_inside_a_word_is_still_answered_field_by_field(string word, string drawn)
    {
        var message = $"Which mailbox should the test mail go out from (from {word})?";
        var answer = new { first = "b", second = "c", feedback = Feedback };
        string[] names = ["first", "second", "feedback"];
        await AskFieldsAsync(new
        {
            first = new { type = "string", @enum = new[] { "a", "b", "c" } },
            second = new { type = "string", @enum = new[] { "a", "b", "c" } },
            feedback = new { type = "string" },
        }, 3, answer, message);
        injector.Screen = () => FieldsScreen(names, message: message.Replace(word, drawn, StringComparison.Ordinal));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(3, Enters());
        Assert.Contains("rereads=0 steady=yes", (await AttemptLineAsync()));
    }
    }

    // The six fields of a form refused live at its first read (#1123): titles too
    // long together for the console, so Copilot CLI 1.0.105's tab bar showed only some.
    static readonly string[] SixTitles =
    [
        "1. Automatic diagnostics default", "1b. Who answers the EEA/UK personal-data question?", "2. Part-answered forms",
        "3. Narrower key check", "4. Structured channel (if the trial works)", "5. CLI updates for launched sessions",
    ];

    const string SixMessage = "Five decisions from the #1135 host answer delivery design. My recommendation is the default on each.";

    async Task<string[]> AskSixAsync(object answer, string[]? titles = null)
    {
        titles ??= SixTitles;
        string[] names = ["diagnostics", "eea", "partial", "keys", "channel", "updates"];
        string[] Options(int n) => [.. Enumerable.Range(0, n).Select(i => $"Option {i + 1}")];
        await AskFieldsAsync(new
        {
            diagnostics = new { type = "string", title = titles[0], description = "Whether a report is sent.", @enum = Options(2) },
            eea = new { type = "string", title = titles[1], description = "Who is asked.", @enum = Options(3) },
            partial = new { type = "string", title = titles[2], description = "What the host does.", @enum = Options(4) },
            keys = new { type = "string", title = titles[3], description = "How narrow.", @enum = Options(2) },
            channel = new { type = "string", title = titles[4], description = "Which channel.", @enum = Options(3) },
            updates = new { type = "string", title = titles[5], description = "When to update.", @enum = Options(2) },
        }, 6, answer, SixMessage);
        return names;
    }

    static readonly object SixAnswer = new { diagnostics = "Option 1", eea = "Option 2", partial = "Option 3", keys = "Option 1", channel = "Option 2", updates = "Option 1" };

    // The form as Copilot CLI 1.0.105 draws it in a console `columns` wide: its rules across it,
    // the question wrapped, and the tab bar `bar` draws at the field it is at.
    List<string> SixScreen(string[] names, int columns, Func<int, string> bar)
    {
        var rows = FieldsScreen(names, message: SixMessage, labels: SixTitles, wrap: columns - 4);
        var at = Array.FindIndex(SixTitles, t => rows.Contains($" {t}:"));
        if (at < 0) { return rows; }
        var whole = TabBar(SixTitles, 0, marked: false);
        return [.. rows.Select(r => r.Trim('\u2500').Length == 0 && r.Length > 0 ? new string('\u2500', columns - 2) : r == whole ? $" {bar(at)}" : r)];
    }

    // `Da`'s bar at field `at` in a console `columns` wide: as many labels as `$fn` fits around
    // it, in the window `Hfn` centres on it, an arrow on each side with labels hidden, counted
    // again with the arrows' room taken out; each label ` <label> `, gaps of one, the selected
    // one `[<label>]` where colour is unavailable.
    static string CliBar(string[] labels, int at, int columns, bool marked)
    {
        int Fits(int room)
        {
            var (used, n, left, right) = (labels[at].Length + 2, 1, at - 1, at + 1);
            while (left >= 0 || right < labels.Length)
            {
                if (right < labels.Length && used + labels[right].Length + 3 <= room) { (used, n, right) = (used + labels[right].Length + 3, n + 1, right + 1); }
                else { right = labels.Length; }
                if (left >= 0 && used + labels[left].Length + 3 <= room) { (used, n, left) = (used + labels[left].Length + 3, n + 1, left - 1); }
                else { left = -1; }
            }
            return n;
        }
        (int Start, int End) Window(int n)
        {
            if (labels.Length <= n) { return (0, labels.Length); }
            var start = Math.Clamp(at - n / 2, 0, labels.Length - n);
            return (start, start + n);
        }
        var room = columns - 4;
        var (s, e) = Window(Fits(room));
        if (s > 0 || e < labels.Length) { (s, e) = Window(Fits(room - (s > 0 ? 2 : 0) - (e < labels.Length ? 2 : 0))); }
        var shown = string.Join(" ", labels[s..e].Select((l, i) => marked && s + i == at ? $"[{l}]" : $" {l} "));
        return $"{(s > 0 ? "\u2190 " : "")}{shown}{(e < labels.Length ? " \u2192" : "")}  ";
    }

    public sealed partial class Early : AnswerFlowTests
    {
    [Theory]
    // In colour, and with the field being answered in the bar's brackets where colour is
    // unavailable.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_six_field_form_whose_whole_tab_bar_fits_a_wide_window_is_answered_field_by_field(bool marked)
    {
        var names = await AskSixAsync(SixAnswer);
        injector.Screen = () => SixScreen(names, 260, at => CliBar(SixTitles, at, 260, marked));
        Assert.DoesNotContain("\u2192", CliBar(SixTitles, 0, 260, marked));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, SixAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(6, Enters());
        Assert.Contains("check=none", (await AttemptLineAsync()));
    }

    [Fact]
    public async Task A_six_field_form_with_long_titles_is_answered_in_a_console_wide_enough_for_its_whole_bar()
    {
        var names = await AskSixAsync(SixAnswer);
        var columns = 250;
        injector.Screen = () => SixScreen(names, columns, at => CliBar(SixTitles, at, columns, marked: true));
        Assert.All(Enumerable.Range(0, SixTitles.Length), at => Assert.DoesNotContain("\u2192", CliBar(SixTitles, at, columns, marked: true)));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, SixAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(6, Enters());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_six_field_form_whose_tab_bar_hides_titles_is_answered_field_by_field(bool marked)
    {
        // At 102 columns the six titles do not fit across the bar: it shows two of them and an
        // arrow for those hidden (#1123). That is how the CLI draws a wide form, so each field
        // is still found by the window around it, and the answer goes (#1554).
        var names = await AskSixAsync(SixAnswer);
        injector.Screen = () => SixScreen(names, 102, at => CliBar(SixTitles, at, 102, marked));
        Assert.Contains("\u2192", CliBar(SixTitles, 0, 102, marked));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, SixAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(6, Enters());
    }
    }

    // The nine-field card of #1554, refused live at 13:10 PT with "titles are too long": titles
    // of 40 to 80 characters, so the bar shows a few of them at a time in any console.
    static readonly string[] NineTitles =
    [
        "1. Should the host launch sessions at a wider console?", "2. Who owns the first diagnosis of a refused answer?",
        "3. Which model family reviews the second receipt on this change?", "4. Keep the hidden-title check at the first field?",
        "5. How long may a card wait before it is closed for the person?", "6. Show the reason in the app or only in the log?",
        "7. Which machines get the fix before the others do today?", "8. Do refused answers also post a short note to the hub?",
        "9. Anything else the owner wants asked before the work starts?",
    ];

    public sealed partial class Early : AnswerFlowTests
    {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_nine_field_card_with_long_titles_is_answered_field_by_field(bool marked)
    {
        string[] names = ["a", "b", "c", "d", "e", "f", "g", "h", "i"];
        await AskFieldsAsync(new
        {
            a = new { type = "string", title = NineTitles[0], @enum = new[] { "Yes", "No" } },
            b = new { type = "string", title = NineTitles[1], @enum = new[] { "Yes", "No" } },
            c = new { type = "string", title = NineTitles[2], @enum = new[] { "Yes", "No" } },
            d = new { type = "string", title = NineTitles[3], @enum = new[] { "Yes", "No" } },
            e = new { type = "string", title = NineTitles[4], @enum = new[] { "Yes", "No" } },
            f = new { type = "string", title = NineTitles[5], @enum = new[] { "Yes", "No" } },
            g = new { type = "string", title = NineTitles[6], @enum = new[] { "Yes", "No" } },
            h = new { type = "string", title = NineTitles[7], @enum = new[] { "Yes", "No" } },
            i = new { type = "string", title = NineTitles[8], @enum = new[] { "Yes", "No" } },
        }, 9, new { a = "Yes", b = "No", c = "Yes", d = "No", e = "Yes", f = "No", g = "Yes", h = "No", i = "Yes" }, "Nine decisions.");
        var columns = 250;
        injector.Screen = () =>
        {
            var rows = FieldsScreen(names, message: "Nine decisions.", labels: NineTitles, wrap: columns - 4);
            var at = Array.FindIndex(NineTitles, t => rows.Contains($" {t}:"));
            var whole = TabBar(NineTitles, 0, marked: false);
            return at < 0 ? rows : [.. rows.Select(r => r.Trim('\u2500').Length == 0 && r.Length > 0 ? new string('\u2500', columns - 2) : r == whole ? $" {CliBar(NineTitles, at, columns, marked)}" : r)];
        };
        Assert.Contains("\u2192", CliBar(NineTitles, 0, columns, marked));
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { a = "Yes", b = "No", c = "Yes", d = "No", e = "Yes", f = "No", g = "Yes", h = "No", i = "Yes" }, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(9, Enters());
    }


    [Theory]
    [InlineData(80, false)]
    [InlineData(120, false)]
    [InlineData(200, false)]
    [InlineData(80, true)]
    public async Task A_three_field_long_title_colour_boolean_and_text_card_is_delivered_even_after_a_refusal(int columns, bool refuseFirst)
    {
        string[] titles =
        [
            "Which of these three colors would you prefer for the status indicator light today",
            "Would you like this status indicator light to remain enabled while the machine is working on the next task in this session",
            "Please describe anything else you would like us to know before we apply this status indicator preference to the current session",
        ];
        string[] names = ["colour", "enabled", "notes"];
        var answer = new { colour = "Red", enabled = true, notes = "Test" };
        await AskFieldsAsync(new
        {
            colour = new { type = "string", title = titles[0], @enum = new[] { "Red", "Green", "Blue" } },
            enabled = new { type = "boolean", title = titles[1] },
            notes = new { type = "string", title = titles[2] },
        }, 3, answer, "Three preferences.");
        var ch = await OpenAsync();
        if (refuseFirst)
        {
            injector.Screen = () => ["The form is being redrawn"];
            Assert.Equal("refused", (await AnswerAsync(ch, answer, question: "q2")).Outcome);
            Assert.Empty(injector.Attempts);
            Assert.Equal("q2", source.Get(Id)?.Question?.Id);
        }
        injector.Screen = () =>
        {
            var rows = FieldsScreen(names, message: "Three preferences.", labels: titles);
            var at = Array.FindIndex(names, n => rows.Contains($"Field: {n}"));
            if (at < 0) { return rows; }
            var bar = Wrapped($"[{titles[at]}]", columns - 8).ToList();
            var middle = bar.Count / 2;
            bar[middle] = (at > 0 ? "\u2190 " : "") + bar[middle] + (at < 2 ? " \u2192" : "");
            var heading = $" {titles[at]}{(at < 2 ? ":" : "")}";
            return [.. rows.SelectMany(r => r == TabBar(titles, 0, false) ? bar.Select(l => " " + l)
                : r == heading ? Wrapped(r.TrimStart(' '), columns - 4).Select(l => " " + l)
                : r == rows[0] ? [new string('\u2500', columns - 2)] : new[] { r })];
        };

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(3, Enters());
    }
    }

    // A form taller than its window, as Copilot CLI drew one in a 120 by 30 console on node-c, read
    // with agent-bridge-injector --screen (#1123, #1193): a question of twelve long paragraphs
    // over a list, a Yes/No and a text field. Only the form's bottom shows, its rule on the last
    // row; its heading and top rule, and the first three paragraphs, are above the window.
    const string TallParagraph = "This is a long question drawn the way an agent asks one when it explains its reasoning at length before it asks, so that the form grows taller than the console window that shows it.";

    static readonly string TallMessage = string.Join("\n", Enumerable.Range(1, 12).Select(n => $"{n}. {TallParagraph}"));

    static List<string> TallScreen() =>
        [.. File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "fixtures", "screens", "copilot-tall-form.txt"))];

    async Task AskTallAsync(string firstTitle = "Which approach") => await AskFieldsAsync(new
    {
        approach = new { type = "string", title = firstTitle, @enum = new[] { "first", "second", "third" } },
        proceed = new { type = "boolean", title = "Proceed now" },
        notes = new { type = "string", title = "Notes" },
    }, 3, new { approach = "second", proceed = true, notes = "Go" }, TallMessage);

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_form_taller_than_the_sessions_window_is_answered_using_its_event_stream()
    {
        await AskTallAsync();
        injector.Screen = () => Enters() == 0 ? TallScreen()
            : FieldsScreen(["approach", "proceed", "notes"], message: TallMessage, labels: ["Which approach", "Proceed now", "Notes"]);
        Assert.Equal(30, TallScreen().Count);
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { approach = "second", proceed = true, notes = "Go" }, question: "q2");

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        Assert.Equal(3, Enters());
    }

    [Fact]
    public async Task The_bottom_of_a_form_whose_fields_are_not_the_questions_is_not_named_as_too_tall()
    {
        await AskTallAsync("Which plan");
        injector.Screen = TallScreen;
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { approach = "second", proceed = true, notes = "Go" }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("no longer showed the question's form", reason);
        Assert.Empty(injector.Attempts);
        Assert.Contains("check=field-heading", await AttemptLineAsync());
    }

    [Fact]
    public async Task A_form_whose_top_rule_shows_without_its_own_heading_is_not_named_as_too_tall()
    {
        // An MCP server's form, whole on screen: its heading is not Copilot's, but its top rule
        // shows, so it is not a form clipped by the window.
        await AskTallAsync();
        injector.Screen = () => [new string('\u2500', 120), " github needs information.", .. TallScreen().Skip(2)];
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { approach = "second", proceed = true, notes = "Go" }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("no longer showed the question's form", reason);
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task A_form_that_differs_from_the_question_only_in_a_title_its_tab_bar_hides_is_refused_when_the_bar_reaches_it()
    {
        // The question's last title is not the one on screen, but at the first field the bar
        // shows only the first two: message, labels shown, heading and hints all read the same.
        // The first field is answered on that reading; at the last field the bar shows the
        // differing title, and the form is refused there, never delivered (#1137 review, #1554).
        string[] asked = [.. SixTitles[..5], "5. CLI updates for archived sessions"];
        var names = await AskSixAsync(SixAnswer, asked);
        injector.Screen = () => SixScreen(names, 102, at => CliBar(SixTitles, at, 102, marked: false));
        Assert.Equal(CliBar(asked, 0, 102, marked: false), CliBar(SixTitles, 0, 102, marked: false));
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, SixAnswer, question: "q2");

        Assert.Equal("unconfirmed", outcome);
    }

    [Theory]
    // Labels hidden with no arrow to say so, and a window that is not the one the CLI draws at
    // this field (the next field's labels, the field being answered not among them).
    [InlineData("no-arrow")]
    [InlineData("elsewhere")]
    public async Task A_tab_bar_that_is_not_the_window_drawn_at_this_field_gets_no_keys(string bar)
    {
        var names = await AskSixAsync(SixAnswer);
        injector.Screen = () => SixScreen(names, 102, at => bar == "no-arrow"
            ? $" {SixTitles[0]}   {SixTitles[1]}  "
            : $"\u2190  {SixTitles[2]}    {SixTitles[3]}   \u2192  ");
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, SixAnswer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("did not name the question's fields as the form draws them at this field", reason);
        Assert.DoesNotContain("no longer showed", reason);
        Assert.Empty(injector.Attempts);
        Assert.Contains("check=bar@", (await AttemptLineAsync()));
    }
    }

    // A three-field form refused live on Copilot CLI 1.0.106 at 120 columns (#1123): titles
    // of full sentences, each longer than the bar's row on its own.
    static readonly string[] LongTitles =
    [
        "Licence/notice/source packaging (AGPL text, third-party notices, SBOM licence fields, source link; all verified)",
        "Release signing and provenance (Authenticode on every binary, SLSA attestations, checksums with every new release)",
        "Support and data handling (who answers the EEA/UK personal-data question, log retention, crash reports: opt-in)",
    ];

    // Such a form as 1.0.106 draws it in a console 120 wide: its own strip above the form, and a
    // bar (`_l`) with room for not even one title, so it shows the field's alone (`kHi`), wrapped
    // over rows, "→" beside its first row as fields follow ("←" as fields come before). `shown`
    // is the title drawn there, the question's own unless given.
    List<string> LongScreen(string[] names, bool marked, string? shown = null)
    {
        var rows = FieldsScreen(names, message: "Three release decisions.", labels: LongTitles);
        var at = Array.FindIndex(LongTitles, t => rows.Contains($" {t}:"));
        if (at < 0) { return rows; }
        var title = shown ?? LongTitles[at];
        var lines = Wrapped(marked ? $"[{title}]" : title, 100).ToList();
        var bar = lines.Select((l, i) => i == 0 ? $" {(at > 0 ? "\u2190 " : "")}{l}{(at < LongTitles.Length - 1 ? " \u2192" : "")}" : $"   {l}");
        var whole = TabBar(LongTitles, 0, marked: false);
        return
        [
            " Current Sessions Issues Pull requests Gists", "",
            .. rows.SelectMany(r => r == whole ? bar : [r.StartsWith(" enter accept", StringComparison.Ordinal) ? $" \u2191/\u2193 select \u00B7{r}" : r]),
        ];
    }

    async Task<string[]> AskLongAsync(object answer)
    {
        await AskFieldsAsync(new
        {
            licence = new { type = "string", title = LongTitles[0], @enum = new[] { "Ship", "Hold", "Ask" } },
            signing = new { type = "string", title = LongTitles[1], @enum = new[] { "Ship", "Hold", "Ask" } },
            support = new { type = "string", title = LongTitles[2], @enum = new[] { "Ship", "Hold" } },
        }, 3, answer, "Three release decisions.");
        return ["licence", "signing", "support"];
    }

    public sealed partial class Late : AnswerFlowTests
    {
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_form_whose_tab_bar_wraps_one_long_title_over_rows_is_answered_field_by_field(bool marked)
    {
        // The bar shows the field's title alone, over two rows, the others hidden. Read as one
        // row, this was refused as a form gone (check=bar@29 live, #1123), then as titles too
        // long to check; it is how the CLI draws the bar, and the answer goes (#1554).
        var answer = new { licence = "Ship", signing = "Hold", support = "Ship" };
        var names = await AskLongAsync(answer);
        injector.Screen = () => LongScreen(names, marked);
        Assert.Equal(2, Wrapped(LongTitles[0], 100).Count());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(3, Enters());
    }

    [Fact]
    public async Task A_wrapped_tab_bar_showing_another_title_gets_no_keys_and_says_the_field_cannot_be_checked()
    {
        var answer = new { licence = "Ship", signing = "Hold", support = "Ship" };
        var names = await AskLongAsync(answer);
        injector.Screen = () => LongScreen(names, marked: false, shown: LongTitles[1]);
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("did not name the question's fields as the form draws them at this field", reason);
        Assert.Empty(injector.Attempts);
        Assert.Contains("check=bar@", (await AttemptLineAsync()));
    }

    [Theory]
    // The question says "Now here"; the screen shows a form that says "Nowhere" (or
    // "enteraccept") in one place, in a row of its own, every other row the same. Read with
    // their spaces left out, the two read alike, and the keys went to a form that is not this
    // question (#1137 review). A space is missing only where a row breaks.
    [InlineData("bar")]
    [InlineData("message")]
    [InlineData("hints")]
    public async Task A_form_that_says_Nowhere_where_the_question_says_Now_here_gets_no_keys(string where)
    {
        const string Message = "Put it Now here or archive it?";
        var answer = new { pick = "b", here = "c", archive = "a" };
        string[] names = ["pick", "here", "archive"];
        await AskFieldsAsync(new
        {
            pick = new { type = "string", @enum = new[] { "a", "b", "c" } },
            here = new { type = "string", title = "Now here", @enum = new[] { "a", "b", "c" } },
            archive = new { type = "string", title = "Archive", @enum = new[] { "a", "b", "c" } },
        }, 3, answer, Message);
        injector.Screen = () =>
        {
            var rows = FieldsScreen(names, message: where == "message" ? Message.Replace("Now here", "Nowhere", StringComparison.Ordinal) : Message,
                labels: where == "bar" ? ["pick", "Nowhere", "Archive"] : ["pick", "Now here", "Archive"]);
            return where == "hints" ? [.. rows.Select(r => r.Replace("enter accept", "enteraccept", StringComparison.Ordinal))] : rows;
        };
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Empty(injector.Attempts);
        Assert.Contains($"check={where}@", (await AttemptLineAsync()));
    }

    [Theory]
    // The question says "Now here"; the row breaks at its space, which the CLI leaves out or
    // draws at the start of the next row.
    [InlineData("Now\nhere")]
    [InlineData("Now\n here")]
    public async Task A_question_and_titles_with_spaces_are_still_this_questions_where_a_row_breaks_at_one(string drawn)
    {
        const string Message = "Put it Now here or archive it?";
        var answer = new { pick = "b", here = "c", archive = "a" };
        string[] names = ["pick", "here", "archive"];
        await AskFieldsAsync(new
        {
            pick = new { type = "string", @enum = new[] { "a", "b", "c" } },
            here = new { type = "string", title = "Now here", @enum = new[] { "a", "b", "c" } },
            archive = new { type = "string", title = "Archive", @enum = new[] { "a", "b", "c" } },
        }, 3, answer, Message);
        injector.Screen = () => FieldsScreen(names, message: Message.Replace("Now here", drawn, StringComparison.Ordinal), labels: ["pick", "Now here", "Archive"]);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(3, Enters());
    }

    [Fact]
    public async Task A_question_broken_after_a_hyphen_whose_next_row_starts_with_a_space_gets_no_keys()
    {
        // The CLI breaks "ag-test-ops" after the hyphen and starts the next row at the
        // question's column. A row that starts a space further in says "ag- test-ops": another
        // question (#1137 review).
        const string Message = "Which mailbox should the test mail go out from (from ag-test-ops)?";
        var answer = new { first = "b", second = "c" };
        string[] names = ["first", "second"];
        await AskFieldsAsync(new
        {
            first = new { type = "string", @enum = new[] { "a", "b", "c" } },
            second = new { type = "string", @enum = new[] { "a", "b", "c" } },
        }, 2, answer, Message);
        injector.Screen = () => FieldsScreen(names, message: Message.Replace("ag-test-ops", "ag-\n test-ops", StringComparison.Ordinal));
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Empty(injector.Attempts);
        Assert.Contains("check=message@", (await AttemptLineAsync()));
    }

    [Theory]
    // A form of one field has no tab bar: its heading alone says which field it is. Titled
    // "Pick one", a form whose heading shows "Pick  one" or "Pick\u00A0one" is another form's
    // (#1137 review).
    [InlineData("Pick  one")]
    [InlineData("Pick\u00A0one")]
    public async Task A_single_field_form_whose_heading_shows_spaces_its_title_has_not_gets_no_keys(string shown)
    {
        var answer = new { pick = "b" };
        await AskFieldsAsync(new { pick = new { type = "string", title = "Pick one", @enum = new[] { "a", "b", "c" } } }, 1, answer);
        injector.Screen = () => FieldsScreen(["pick"], labels: [shown]);
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Empty(injector.Attempts);
        Assert.Contains("check=field-heading@", (await AttemptLineAsync()));
    }

    [Theory]
    // A window too narrow for the key hints wraps them, between two of them, inside one, or
    // inside a word of one (#910): they still say the form is at its field.
    [InlineData(" enter accept · ctrl+d decline ·", " esc cancel")]
    [InlineData(" enter accept · ctrl+d decline · esc", " cancel")]
    [InlineData(" enter accept · ctrl+d dec", " line · esc cancel")]
    public async Task Key_hints_a_narrow_window_wraps_still_let_a_single_lists_answer_go(string first, string second)
    {
        IEnumerable<string> Narrow(string row) => row.Contains("esc cancel", StringComparison.Ordinal) ? [first, second] : [row];
        injector.Screen = () => [.. WhichOne.SelectMany(Narrow)];
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        Assert.Equal(1, Enters());
    }

    [Fact]
    public async Task A_form_read_mid_redraw_is_read_again_and_its_answer_goes_once_it_shows()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        // Streaming output redraws the screen: read in the middle of it, the form had no bottom
        // rule yet, and that one read refused the answer (#1123). Read again, it shows.
        DateTime? first = null;
        injector.Screen = () =>
        {
            first ??= clock.GetUtcNow().UtcDateTime;
            return clock.GetUtcNow().UtcDateTime - first < TimeSpan.FromMilliseconds(300) ? [.. WhichOne.Take(WhichOne.Count - 3)] : WhichOne;
        };
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        lock (logged) { Assert.Contains(logged, m => m.Contains("showed the form at its next field when read again", StringComparison.Ordinal)); }
        Assert.Contains("steady=no", (await AttemptLineAsync()));
    }

    [Fact]
    public async Task Keys_refused_because_output_scrolled_above_the_form_are_typed_again_at_the_same_field()
    {
        // Output drawn above the form between the host's read and its keys: the worker refuses
        // keys held to rows that moved, and that one refusal left the form unanswered (#1123).
        // Read again, the form shows the same field drawn the same, so they go again.
        var scrolled = false;
        injector.Screen = () => scrolled ? ["\u25CF more output", .. WhichOne] : WhichOne;
        injector.Holding = _ => { if (injector.Attempts.Count == 1) { scrolled = true; } };
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        Assert.Single(injector.Refused);
        Assert.Equal(1, Enters());
        Assert.Contains("retries=1", (await AttemptLineAsync()));
    }

    [Fact]
    public async Task Keys_refused_while_a_busy_session_streams_output_wait_for_the_form_to_come_back()
    {
        // Other sessions' replies landing make the agent stream output for seconds, the form not
        // drawn meanwhile: past FormRecheck the answer used to stop with "the session's screen
        // changed before the next key could go" (#1497). The screen is still moving, so it waits.
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        long? refusedAt = null;
        var reads = 0;
        injector.Screen = () => refusedAt is { } at && clock.GetElapsedTime(at) < TimeSpan.FromMilliseconds(2600)
            ? [$"\u25CF streaming output {Interlocked.Increment(ref reads)}"]
            : WhichOne;
        injector.Holding = _ => { if (injector.Attempts.Count == 1) { refusedAt = clock.GetTimestamp(); } };
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        Assert.Equal(1, Enters());
        Assert.Single(injector.Refused);
        Assert.True(refusedAt is { } at && clock.GetElapsedTime(at) >= TimeSpan.FromMilliseconds(2600));
    }

    [Fact]
    public async Task Keys_that_waited_for_the_typing_slot_past_the_recheck_window_are_still_read_again_and_typed()
    {
        // Another delivery's reply held the typing slot for longer than FormRecheck and drew output
        // into the session meanwhile: the keys were then refused and found the re-read window
        // already spent, so a phone answer failed with "the session's screen changed before the
        // next key could go" (#1497). The window runs from the refusal. The queue wait is on the
        // answerer's clock, moved on by hand.
        var clock = new SkewClock();
        Serve(Answerer(time: clock));
        var scrolled = false;
        injector.Screen = () => scrolled ? ["\u25CF a reply landed", .. WhichOne] : WhichOne;
        injector.Holding = _ =>
        {
            if (injector.Attempts.Count != 1) { return; }
            clock.Skew = TimeSpan.FromSeconds(11);
            scrolled = true;
        };
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        Assert.Single(injector.Refused);
        Assert.Equal(1, Enters());
    }
    }

    sealed class SkewClock : TimeProvider
    {
        long skew;
        public TimeSpan Skew { set => Interlocked.Exchange(ref skew, (long)(value.TotalSeconds * TimestampFrequency)); }
        public override long GetTimestamp() => base.GetTimestamp() + Interlocked.Read(ref skew);
    }

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_field_drawn_differently_when_its_Enter_was_refused_gets_no_Enter()
    {
        // The pointer moved off the option the keys walked to before its Enter (something else
        // pressed a key): an Enter now would pick another option, so it is never typed again.
        var moved = false;
        injector.Screen = () => moved ? Framed("Which one?", ["pick"], 0, ["    a", "    b", "  \u276F c"]) : WhichOne;
        injector.Holding = plan => { if (HasEnterOnly(plan)) { moved = true; } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("unconfirmed", outcome);
        Assert.Contains("screen changed", reason);
        Assert.Equal(0, Enters());
        Assert.True(HasEnterOnly(Assert.Single(injector.Refused)));
    }

    [Fact]
    public async Task A_refusal_logs_which_check_failed_and_the_screens_outline_but_never_its_words()
    {
        injector.Screen = () => [.. WhichOne.Select(r => r.Replace("Which one?", "Which branch?", StringComparison.Ordinal))];
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("refused", outcome);
        var attempt = await AttemptLineAsync();
        Assert.Contains("fields=1 shape=choice3 ", attempt);
        Assert.Contains("steady=no", attempt);
        Assert.Contains("check=message@2 ", attempt);
        Assert.EndsWith("outcome=refused resume=- resumes=0", attempt);
        lock (logged)
        {
            var refusal = Assert.Single(logged, m => m.Contains("is not the form at its next field", StringComparison.Ordinal));
            Assert.Contains($"rows={WhichOne.Count} ", refusal);
            Assert.Contains("check=message@2", refusal);
            Assert.DoesNotContain(logged, m => m.Contains("branch", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    // The session's own output above the form, an agent's numbered list in it reading "1. Yes":
    // right above the form, as it is drawn into the console (no pointer, the conversation's
    // scrollbar down its right), or further up, under more output (Copilot 4484009805).
    [InlineData("right above")]
    [InlineData("scrollbar")]
    [InlineData("further up")]
    public async Task A_numbered_list_in_the_sessions_output_above_the_form_does_not_stop_the_answer(string where)
    {
        List<string> output = where switch
        {
            "right above" => ["\u25CF Which should I do?", "  1. Yes", "  2. No", ""],
            "scrollbar" => ["\u25CF Which should I do?           \u2503", "  1. Yes                      \u2503", "  2. No                       \u2503", "                             \u2503"],
            _ => ["\u25CF Plan:", "1. Yes, build it", "2. Test it", "3. No release", "", "\u25CB Asking user", ""],
        };
        injector.Screen = () => [.. output, .. WhichOne];
        injector.OnInject = () => { if (Enters() == 1) { Fixture.Append(events, Recorded("q1", new { pick = "b" })); } };
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("delivered", (string?)null), (outcome, reason));
        Assert.Equal(1, Enters());
    }

    [Theory]
    // A permission prompt drawn right against the form, as Copilot CLI 1.0.105 draws one (its
    // list under the pointer, its key hints, its box when it has one): above it, bare or boxed,
    // or under it, still stops the answer before any key.
    [InlineData("above")]
    [InlineData("above, boxed with hints")]
    [InlineData("screen reader")]
    [InlineData("under")]
    public async Task A_permission_prompt_drawn_against_the_form_still_stops_the_answer(string where)
    {
        await using var clock = new PollClock(frozen: true);
        Serve(Answerer(time: clock));
        var rechecking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        clock.OnNextWait(() => rechecking.TrySetResult());
        List<string> prompt = where switch
        {
            "above, boxed with hints" => ["\u256D\u2500\u2500\u2500\u2500\u256E", "\u2502 Run command \u2502", "\u2502 Do you want to run this command? \u2502", "\u2502 \u276F 1. Yes \u2502", "\u2502   2. Yes, and approve git for the rest of the running \u2502", "\u2502      session \u2502", "\u2502   3. No, and tell Copilot what to do differently (Esc to stop) \u2502", "\u2502 \u2502", "\u2502 \u2191\u2193 to navigate \u00B7 enter to select \u00B7 esc to \u2502", "\u2502 cancel \u2502", "\u2570\u2500\u2500\u2500\u2500\u256F"],
            "screen reader" => ["Allow Copilot to run this command?", "  1. Yes", "Current selection: 2. No (Esc)", ""],
            _ => ["Allow Copilot to run this command?", " \u276F 1. Yes", "   2. No (Esc)", "", " \u2191\u2193 to navigate \u00B7 enter to select \u00B7 esc to cancel"],
        };
        injector.Screen = () => where == "under" ? [.. WhichOne, .. prompt] : [.. prompt, "", .. WhichOne];
        var ch = await OpenAsync();

        var answering = AnswerAsync(ch, new { pick = "b" });
        try
        {
            // Observe the refusal's recheck with its budget held still, however late this test resumes.
            await rechecking.Task.WaitAsync(Patience);
            Assert.False(answering.IsCompleted);
            Assert.Empty(injector.Attempts);
        }
        finally { clock.Run(); }
        var (outcome, reason) = await answering;

        Assert.Equal("refused", outcome);
        Assert.Contains("permission prompt", reason);
        Assert.Empty(injector.Attempts);
    }
    }

    // ---- the checks between writes (Copilot review 5783440771) ----

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_delegates_question_asked_between_writes_stops_the_answer_though_its_form_reads_the_same()
    {
        // The delegate's form reads exactly as this one does, so the screen checks would pass;
        // the session's listing keeps this question's id. Only the transcript tells them apart.
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () =>
        {
            if (injector.Plans.Count == 1)
            {
                Fixture.Append(events, DelegateAsk("q9", second++));
            }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("asked another question", result.GetProperty("reason").GetString());
        Assert.Single(injector.Plans);
    }
    }

    // A delegate's ask reading exactly as q2's form does.
    static string DelegateAsk(string id, int s) => Copilot.ToolStart(id, "ask_user", new
    {
        message = "Approve the mark?",
        requestedSchema = new
        {
            properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } }, feedback = new { type = "string", title = "Feedback (optional)" } },
            required = new[] { "pick" },
        },
    }, s, "helper");

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_delegates_question_already_waiting_at_the_first_key_is_refused_with_nothing_typed()
    {
        // Written after the session's listing was last read: only the transcript says so.
        await AskFormAsync();
        DrawsWords();
        Fixture.Append(events, DelegateAsk("q8", second++));
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, FormAnswer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("more than one prompt waiting", reason);
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task A_delegates_question_closing_as_another_opens_between_writes_is_not_taken_for_none_and_nothing_is_typed()
    {
        // Two asks waiting, then one closes and another opens: counted, nothing changed (Trust's
        // #510 re-review). Asks are told apart by their call ids, and one other than this
        // question's refuses it before the first key.
        await AskFormAsync();
        DrawsWords();
        Fixture.Append(events, DelegateAsk("q8", second++));
        injector.Holding = _ => Fixture.Append(events, Copilot.ToolDone("q8", second++, agentId: "helper"), DelegateAsk("q9", second++));
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, FormAnswer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task A_question_marked_for_the_machine_while_its_answer_waits_for_the_typing_slot_gets_nothing()
    {
        // A delegate's question opens beside it while another session's answer holds the slot:
        // the listing marks it for the machine, keeping its id (Trust's #510 re-review).
        const string Second = "77777777-7777-4777-8777-777777777777";
        var other = f.CopilotSession(Second, 200, name: "Second session");
        Fixture.Append(other, Copilot.User("go", 1), Ask("r1", 2));
        f.Processes.Run(AgentKind.Copilot, 200);
        await source.RefreshAsync();
        var gate = new DeliveryGate { TypingQueued = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        Serve(Answerer(gate: gate));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        injector.Gate = release.Task;
        injector.OnInject = () => Fixture.Append(events, Recorded("q1", new { pick = "b" }));
        var ch = await OpenAsync();

        var first = AnswerAsync(ch, new { pick = "b" });
        await injector.Started.Task.WaitAsync(Patience);
        var waiting = ch.RequestAsync(Ops.SessionAnswer, new { id = Second, question = "r1", request = Guid.NewGuid().ToString(), fields = new { pick = "a" } });
        try
        {
            await gate.TypingQueued.Task.WaitAsync(Patience);
            Assert.False(waiting.IsCompleted);
            Fixture.Append(other, Copilot.ToolStart("r9", "ask_user", new { message = "Which one?", requestedSchema = new { properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } } } } }, 3, "helper"));
            await source.RefreshAsync();
            Assert.True(source.Get(Second)?.Question is { Id: "r1", AnswerAtMachine: true });
        }
        finally { release.TrySetResult(); }

        Assert.Equal("delivered", (await first).Outcome);
        Assert.Equal("refused", (await waiting).GetProperty("result").GetProperty("outcome").GetString());
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task A_question_asked_after_a_turn_ended_on_an_error_is_answered_though_that_turn_left_prompts_waiting()
    {
        // The turn ended on an error with q1 and a permission request still open, as the session
        // listing ends them (SessionState.FailTurn). Kept waiting by the answer path, they refused
        // every later answer in the session (Copilot 5784408127).
        Fixture.Append(events, Copilot.Permission("r1", "c1", Copilot.Prompts["commands"], second++),
            Copilot.Event("session.error", new { errorType = "server", statusCode = 500 }, second++),
            Copilot.User("try again", second++), AskForm("q2", second++));
        await source.RefreshAsync();
        Assert.Equal("q2", source.Get(Id)?.Question?.Id);
        DrawsWords();
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_turn_ending_on_an_error_between_writes_stops_the_answer_before_the_listing_or_screen_catch_up()
    {
        // The error closes q2 with nothing on its call; the listing and the screen have not
        // changed yet, so only the waiting asks say so (Copilot 4480250639).
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () =>
        {
            if (injector.Plans.Count == 1) { Fixture.Append(events, Copilot.Event("session.error", new { errorType = "server", statusCode = 500 }, second++)); }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("question was closed", result.GetProperty("reason").GetString());
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task A_question_closed_by_a_turn_ending_error_before_the_first_key_gets_nothing()
    {
        await AskFormAsync();
        DrawsWords();
        Fixture.Append(events, Copilot.Event("session.error", new { errorType = "server", statusCode = 500 }, second++));
        var ch = await OpenAsync();

        var (outcome, _) = await AnswerAsync(ch, FormAnswer, question: "q2");

        Assert.Equal("stale", outcome);
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task A_check_that_fails_after_the_first_write_leaves_the_answer_typed_unconfirmed_and_read_back_later()
    {
        // Thrown on, it reached the catch that says nothing was typed, and the answer was never
        // read back (Copilot 4479319354).
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () => { if (injector.Plans.Count == 1) { probe.Fails = new IOException("the disk went away"); } };
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var first = await AnswerResultAsync(ch, FormAnswer, request);
        Assert.Equal(("unconfirmed", "typed"), (first.GetProperty("outcome").GetString(), Stage(first)));
        Assert.Contains("could not check the session again", first.GetProperty("reason").GetString());
        Assert.Single(injector.Plans);

        probe.Fails = null;
        Fixture.Append(events, Recorded("q2", FormAnswer), Copilot.ToolDone("q2", second++));
        Assert.Equal("delivered", (await AnswerResultAsync(await OpenAsync(), FormAnswer, request)).GetProperty("outcome").GetString());
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task A_transcript_cut_short_between_writes_stops_the_answer_though_it_still_asks_the_question()
    {
        // Copilot only appends: a shorter transcript is not the one the question was found in
        // (Copilot 4479319394, failing closed).
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () =>
        {
            if (injector.Plans.Count == 1)
            {
                var lines = File.ReadAllText(events).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                File.WriteAllText(events, string.Concat(lines.Skip(1).Select(l => l + "\n")));
            }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("replaced or cut short", result.GetProperty("reason").GetString());
        Assert.Single(injector.Plans);
    }

    [Theory]
    // A transcript of the same length put in its place between writes (Copilot 4484702591): byte
    // for byte the same file moved there, or the file rewritten with another call's record of the
    // same question, the form on screen the same and the listing still asking it. Read only for
    // having grown, it was taken for the one the question was found in, and the rest of the keys
    // went. No key goes after it.
    [InlineData("moved into place")]
    [InlineData("rewritten")]
    public async Task A_transcript_replaced_by_one_of_the_same_length_between_writes_stops_the_answer(string how)
    {
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () =>
        {
            if (injector.Plans.Count == 1)
            {
                var bytes = File.ReadAllBytes(events);
                if (how == "moved into place")
                {
                    File.WriteAllBytes(events + ".new", bytes);
                    File.Move(events + ".new", events, overwrite: true);
                    return;
                }
                // Another call's start of the same question: one digit of its own record's time.
                var at = Array.FindLastIndex(bytes, b => b is >= (byte)'0' and <= (byte)'9');
                bytes[at] = bytes[at] == (byte)'1' ? (byte)'2' : (byte)'1';
                File.WriteAllBytes(events, bytes);
            }
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("replaced or cut short", result.GetProperty("reason").GetString());
        Assert.Single(injector.Plans);
    }
    }

    // ---- the form's own heading, never a row of it that reads the same (Copilot 4478963305) ----

    const string FormHeading = "Copilot needs information.";

    // A one-list form, its caret moved down once for each Down typed, gone once it takes an Enter.
    List<string> ListScreen(string message, string label, string[] options)
    {
        lock (injector.Plans)
        {
            if (injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Enter))) { return ["(sent)"]; }
            var caret = injector.Plans.Sum(p => p.Plan.Sends.Sum(s => (s.Text.Length - s.Text.Replace(KeyPlan.Down, "").Length) / KeyPlan.Down.Length));
            return Framed(message, [label], 0, options.Select((o, i) => i == caret ? $"  \u276F {o}" : $"    {o}"));
        }
    }

    public sealed partial class Late : AnswerFlowTests
    {
    [Theory]
    // Highlighted as the form opens, it reads like the heading only once the walk has moved off
    // it: counted then, the Enter was withheld from a part-typed list.
    [InlineData(0)]
    [InlineData(1)]
    public async Task An_option_reading_like_the_forms_heading_is_the_lists_own_and_the_answer_goes_whole(int at)
    {
        string[] options = ["a", "b", "c"];
        options[at] = FormHeading;
        await AskFieldsAsync(new { pick = new { type = "string", @enum = options } }, 1, new { pick = "c" });
        injector.Screen = () => ListScreen("Tell me", "pick", options);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { pick = "c" }, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Empty(injector.Refused);
        Assert.Equal(1, Enters());
    }

    [Theory]
    [InlineData("question")]
    [InlineData("title")]
    public async Task A_question_or_a_field_title_reading_like_the_forms_heading_is_the_forms_own_and_the_answer_goes(string where)
    {
        object properties = where == "title" ? new { note = new { type = "string", title = FormHeading } } : new { note = new { type = "string" } };
        var message = where == "question" ? FormHeading : "Tell me";
        await AskFieldsAsync(properties, 1, new { note = Feedback }, message);
        injector.Screen = () => FieldsScreen(["note"], message: message, labels: where == "title" ? [FormHeading] : null);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, new { note = Feedback }, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Empty(injector.Refused);
    }

    [Theory]
    // Under this question's whole form: an MCP server's elicitation, whose hints were taken for
    // the form's own, or an input in shell mode (#510 review, Copilot 4479698033). The CLI draws
    // nothing under a form it is showing, so keys would go to what is drawn there.
    [InlineData("mcp")]
    [InlineData("shell")]
    public async Task Anything_drawn_under_the_questions_form_refuses_the_answer_before_any_key(string under)
    {
        injector.Screen = () => under == "mcp"
            ? [.. WhichOne, .. Framed("Which one?", ["pick"], 0, ["  \u276F a", "    b", "    c"]).Select(r => r.Replace("Copilot needs information.", "github needs information."))]
            : [.. WhichOne, "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", "\u2503 Execute shell command", "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580", " Shell \u00B7 Allow All"];
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("refused", outcome);
        Assert.Contains("drawn under it", reason);
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task Two_forms_on_the_screen_at_once_are_still_refused_before_any_key()
    {
        injector.Screen = () => [.. WhichOne, .. WhichOne];
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal("refused", outcome);
        Assert.Contains("no longer showed the question's form", reason);
        Assert.Empty(injector.Attempts);
    }

    [Fact]
    public async Task A_permission_prompt_opening_between_two_lists_gets_none_of_the_second_lists_keys()
    {
        // Each field is its own write, made only once the form shows it and the question is still
        // asked: a prompt opening as the first list takes its Enter gets nothing more (#510 review).
        var answer = new { first = "b", second = "c", feedback = Feedback };
        string[] names = ["first", "second", "feedback"];
        await AskFieldsAsync(new
        {
            first = new { type = "string", @enum = new[] { "a", "b", "c" } },
            second = new { type = "string", @enum = new[] { "a", "b", "c" } },
            feedback = new { type = "string" },
        }, 3, answer);
        var prompt = false;
        injector.OnInject = () =>
        {
            if (prompt || Enters() != 1) { return; }
            prompt = true;
            Fixture.Append(events, Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, second++, "helper"),
                Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], second++));
        };
        injector.Screen = () => prompt ? ["Allow Copilot to run this command?", "  ❯ 1. Yes", "    2. No"] : FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        // The first list's keys, then its Enter alone; nothing after it.
        Assert.Equal(1, Enters());
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
    }
    }

    // ---- the form, at the field the keys are for, before they are bound (#510 review) ----

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_permission_prompt_that_opens_before_a_lists_Enter_with_nothing_in_the_transcript_gets_no_Enter()
    {
        // The list's keys go, and before its Enter a permission prompt opens whose transcript
        // entry is not written yet. It reads steady, so it would pass for the list settled, and an
        // Enter held to its own rows would approve what it highlights.
        await AskFormAsync();
        injector.Screen = () => Moved() ? PermissionPrompt : FormScreen(false, false);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("permission prompt", result.GetProperty("reason").GetString());
        // The list's keys alone: no Enter, and nothing after them.
        Assert.Equal(0, Enters());
        Assert.Single(injector.Plans);
        Assert.Empty(injector.Refused);
    }

    [Theory]
    // Two lists, or a list then words: the next field's keys are not held to whatever the screen
    // moved to, but only to the form at that field.
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_permission_prompt_that_opens_between_fields_with_nothing_in_the_transcript_gets_none_of_the_next_fields_keys(bool words)
    {
        object answer = words ? new { first = "b", note = Feedback } : new { first = "b", second = "c" };
        string[] names = words ? ["first", "note"] : ["first", "second"];
        await AskFieldsAsync(words
            ? new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, note = new { type = "string" } }
            : new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } },
            2, answer);
        injector.Screen = () => Enters() >= 1 ? PermissionPrompt : FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("permission prompt", result.GetProperty("reason").GetString());
        // The form is left part answered, and the reason says how far it got (#510 review).
        Assert.Contains("only the form's first 1 of 2 fields were answered (\"first\"); the rest were not typed", result.GetProperty("reason").GetString());
        // The first list's keys, then its Enter alone; nothing of the next field, not even tried.
        Assert.Equal(2, injector.Plans.Count);
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
        Assert.Equal(2, injector.Attempts.Count);
    }

    [Theory]
    // A text or number box after a list, headed as 1.0.105 draws it: its title alone, no colon
    // (`Fxn`, `Lxn`). Looked for as "<title>:", it was never found: the list was picked and
    // committed, and the form left half answered (#510 review, Copilot 5780329899).
    [InlineData("string")]
    [InlineData("integer")]
    public async Task A_text_or_number_box_after_a_list_is_found_by_its_title_alone_and_the_form_is_answered_whole(string type)
    {
        object answer = type == "string" ? new { pick = "b", note = Feedback } : new { pick = "b", note = 7 };
        string[] names = ["pick", "note"];
        await AskFieldsAsync(new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } }, note = new { type, title = "Your note" } }, 2, answer);
        injector.Screen = () => FieldsScreen(names, labels: ["pick", "Your note"]);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, Enters());
    }

    [Theory]
    // A later field whose title is white space alone (a text box draws it as a blank row, a list
    // as a lone colon) or holds a line break (the heading split across rows, its colon on the
    // next, while the tab bar's first row still reads as the labels). It is refused before the
    // first key, not found missing once the field before it has been answered (#510 review,
    // Copilot 5780656913; Trust on 412f1b2d), and listed for the machine (Trust on 8335427d).
    // So is one with white space at its ends, a run of spaces, or a space of another kind: how
    // the CLI draws those is not known, and the screen's headings are read exactly as drawn
    // (#1137 review).
    [InlineData("string", "   ")]
    [InlineData("enum", "   ")]
    [InlineData("enum", "Pick\n")]
    [InlineData("enum", "Pick\r")]
    [InlineData("string", "Pick\n")]
    [InlineData("enum", "Pick one ")]
    [InlineData("enum", " Pick one")]
    [InlineData("enum", "Pick  one")]
    [InlineData("enum", "Pick\u00A0one")]
    [InlineData("string", "\u00A0Pick  one ")]
    public async Task A_later_field_whose_title_the_screen_cannot_tell_from_another_is_refused_before_any_key(string kind, string title)
    {
        var answer = new { first = "b", note = kind == "enum" ? "c" : Feedback };
        string[] names = ["first", "note"];
        object note = kind == "enum" ? new { type = "string", @enum = new[] { "a", "b", "c" }, title } : new { type = "string", title };
        await AskFieldsAsync(new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, note }, 2, answer);
        injector.Screen = () => FieldsScreen(names, labels: ["first", title]);
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, answer, question: "q2");

        Assert.Equal(("refused", "this Copilot prompt can only be answered at the machine"), (outcome, reason));
        Assert.True(source.Get(Id)?.Question is { Id: "q2", AnswerAtMachine: true });
        Assert.Empty(injector.Attempts);
    }

    [Theory]
    // The screen shows a form, but not at the field the keys are for: the one before (an Enter
    // not taken, then a repaint), or with no heading the host can find.
    [InlineData("before")]
    [InlineData("unheaded")]
    public async Task Keys_are_held_only_to_the_form_at_the_field_they_are_for(string shows)
    {
        // Exhaust the wrong-field recheck on the service's clock, not the channel request's wall-clock budget.
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        var answer = new { first = "b", second = "c" };
        string[] names = ["first", "second"];
        await AskFieldsAsync(new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } }, 2, answer);
        injector.Screen = () => Enters() < 1 ? FieldsScreen(names)
            : shows == "before" ? Framed("Tell me", names, 0, ["Field: first", .. Input("ok")])
            : [.. Framed("Tell me", names, 1, ["Field: second", .. Input("")]).Select(r => r == " second:" ? " other:" : r)];
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("not at the field \"second\"", result.GetProperty("reason").GetString());
        Assert.Equal(2, injector.Plans.Count);
    }

    [Fact]
    public async Task A_field_that_repaints_back_and_forth_is_taken_only_once_it_reads_the_same_twice_running()
    {
        // After the list's Enter the screen reads the field, the list again, the field, and only
        // then settles on the field as drawn (with its hint). Two reads of the field with the list
        // between them are not two reads running (#510 review): taken there, the words would be
        // held to rows the screen no longer shows.
        await AskFormAsync();
        var flicker = new Queue<List<string>>();
        var queued = false;
        injector.Screen = () =>
        {
            if (!Picked()) { return FormScreen(false, false, moved: Moved()); }
            if (!queued)
            {
                queued = true;
                foreach (var rows in new[] { FormScreen(true, false), FormScreen(false, false, moved: true), FormScreen(true, false) }) { flicker.Enqueue(rows); }
            }
            return flicker.Count > 0 ? flicker.Dequeue() : FormScreen(true, WordsTyped(), hint: "Say what to change");
        };
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Empty(injector.Refused);
        Assert.True(HeldTo(injector.Plans.Single(p => p.Plan.Sends.Any(s => s.Text == Feedback)).Plan, "Say what to change"));
    }

    [Fact]
    public async Task A_screen_that_changes_while_a_write_waits_for_the_typing_slot_gets_none_of_its_keys()
    {
        // The worker reads the screen once it holds the slot, not when the write was handed over:
        // a prompt drawn in between refuses it.
        await AskFormAsync();
        var prompt = false;
        injector.Screen = () => prompt ? ["Allow Copilot to run this command?", "  ❯ 1. Yes", "    2. No"] : FormScreen(Picked(), WordsTyped(), moved: Moved());
        injector.Holding = plan => { if (plan.Sends.Any(s => s.Text == Feedback)) { prompt = true; } };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains(injector.Refused, p => p.Sends.Any(s => s.Text == Feedback));
        Assert.DoesNotContain(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
    }
    }

    // ---- the timing line of an answer typed in parts ----

    static async Task<(List<string> Heard, JsonElement Result)> HearAsync(SecureChannel ch, object data)
    {
        var heard = new List<string>();
        var response = await ch.RequestAsync(Ops.SessionAnswer, data, progress: p => { lock (heard) { heard.Add(p.GetRawText()); } });
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        lock (heard) { return ([.. heard], response.GetProperty("result")); }
    }

    // The answer's one timing line: its injection interval, and when typed was raised, if it was.
    async Task<(long Start, long End, long? Typed)> TimingAsync(string request)
    {
        bool Mine(string m) => m.StartsWith($"answer {request[..8]} timings ", StringComparison.Ordinal);
        await HostWait.UntilAsync(() => { lock (logged) { return logged.Any(Mine); } }, "the timing line", Patience);
        string line;
        lock (logged) { line = logged.Single(Mine); }
        var inject = System.Text.RegularExpressions.Regex.Match(line, @"inject (?<a>\d+)-(?<b>\d+)");
        Assert.True(inject.Success, line);
        var typed = System.Text.RegularExpressions.Regex.Match(line, @"typed (?<t>\d+)");
        return (long.Parse(inject.Groups["a"].Value, System.Globalization.CultureInfo.InvariantCulture),
            long.Parse(inject.Groups["b"].Value, System.Globalization.CultureInfo.InvariantCulture),
            typed.Success ? long.Parse(typed.Groups["t"].Value, System.Globalization.CultureInfo.InvariantCulture) : null);
    }

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_form_typed_in_parts_logs_one_injection_from_its_first_key_to_its_last_and_typed_only_once_at_the_end()
    {
        // The list's keys, its Enter, the words and their Enter are four writes with screen waits
        // between them: the injection is all of them, not the final Enter alone (#510 review).
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var (heard, result) = await HearAsync(ch, new { id = Id, question = "q2", request, fields = FormAnswer, progress = true });

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(["""{"stage":"received"}""", """{"stage":"typed","working":false}"""], heard);
        var (start, end, typed) = await TimingAsync(request);
        Assert.Equal(4, injector.Plans.Count);
        var span = (injector.At[^1] - injector.At[0]).TotalMilliseconds;
        Assert.True(end - start >= span - 5, $"inject {start}-{end} against {span:0} ms between the first and last write");
        Assert.True(typed >= end, $"typed {typed}, inject end {end}");
    }

    [Fact]
    public async Task A_form_stopped_partway_logs_the_injection_of_the_keys_that_went_and_is_never_typed()
    {
        // The words never show, so their Enter is not pressed: keys went, the answer is not all
        // typed, so no typed progress, but the injection of what went is in the line.
        await AskFormAsync();
        injector.Screen = () => FormScreen(Picked(), words: false, moved: Moved());
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var (heard, result) = await HearAsync(ch, new { id = Id, question = "q2", request, fields = FormAnswer, progress = true });

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Equal(["""{"stage":"received"}"""], heard);
        var (start, end, typed) = await TimingAsync(request);
        Assert.Equal(3, injector.Plans.Count);
        Assert.True(end > start, $"inject {start}-{end}");
        Assert.Null(typed);
    }

    [Fact]
    public async Task A_late_record_read_by_a_repeat_asking_for_progress_says_when_it_was_recorded_and_confirmed()
    {
        // Typed, not recorded within the watch; recorded later. The repeat that finds it is told
        // when, as the first watch would have said (#510 review).
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        var data = new { id = Id, question = "q2", request, fields = FormAnswer, progress = true };

        var (_, first) = await HearAsync(ch, data);
        Assert.Equal(("unconfirmed", "typed"), (first.GetProperty("outcome").GetString(), Stage(first)));
        Fixture.Append(events, NowStamped(Recorded("q2", FormAnswer)), Copilot.ToolDone("q2", second++));
        var (_, again) = await HearAsync(await OpenAsync(), data);

        Assert.Equal("delivered", again.GetProperty("outcome").GetString());
        var timings = again.GetProperty("timings");
        Assert.True(timings.TryGetProperty("recorded", out _), timings.GetRawText());
        Assert.True(timings.TryGetProperty("confirmed", out _), timings.GetRawText());
    }
    }

    // A transcript line as Copilot writes it now, so its time falls after the request's.
    static string NowStamped(string line)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(line)!;
        node["timestamp"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture);
        return node.ToJsonString();
    }

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task An_answer_with_words_is_not_typed_at_all_into_a_screen_the_host_cannot_read()
    {
        await AskFormAsync();
        injector.Screen = () => null;
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, FormAnswer, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("could not read the session's screen", reason);
        Assert.Empty(injector.Plans);
        // Nothing typed, so the prompt may still be answered once the screen can be read.
        DrawsWords();
        injector.OnInject = () => { if (Submits(injector.Plans[^1].Plan)) { Fixture.Append(events, Recorded("q2", FormAnswer)); } };
        Assert.Equal("delivered", (await AnswerAsync(ch, FormAnswer, question: "q2")).Outcome);
    }

    [Fact]
    public async Task An_answer_recorded_after_the_timeout_comes_back_delivered_to_a_resend_after_a_reconnect_without_typing_again()
    {
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var first = await AnswerResultAsync(ch, FormAnswer, request);
        Assert.Equal(("unconfirmed", "typed"), (first.GetProperty("outcome").GetString(), Stage(first)));
        var typed = injector.Plans.Count;
        // Not yet recorded: the same answer again.
        Assert.Equal("unconfirmed", (await AnswerResultAsync(ch, FormAnswer, request)).GetProperty("outcome").GetString());

        // Submitted at the machine after the host stopped watching, its Enter a new line in the
        // words, as the owner's was.
        Fixture.Append(events, Recorded("q2", new { pick = "b", feedback = Feedback + "\n" }), Copilot.ToolDone("q2", second++));
        var again = await AnswerResultAsync(await OpenAsync(), FormAnswer, request);

        Assert.Equal("delivered", again.GetProperty("outcome").GetString());
        Assert.Null(Stage(again));
        Assert.Equal(typed, injector.Plans.Count);
    }

    [Fact]
    public async Task An_answer_whose_typing_was_interrupted_comes_back_delivered_once_the_session_records_it()
    {
        // The injector failed while typing the words: some of them may have landed.
        await AskFormAsync();
        DrawsWords();
        injector.OnInject = () =>
        {
            if (injector.Plans[^1].Plan.Sends.Any(s => s.Text == Feedback)) { injector.Result = new(InjectionStatus.Interrupted, "the console went away"); }
        };
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var first = await AnswerResultAsync(ch, FormAnswer, request);
        Assert.Equal(("unconfirmed", "typed"), (first.GetProperty("outcome").GetString(), Stage(first)));
        var typed = injector.Plans.Count;

        Fixture.Append(events, Recorded("q2", FormAnswer), Copilot.ToolDone("q2", second++));
        var again = await AnswerResultAsync(await OpenAsync(), FormAnswer, request);

        Assert.Equal("delivered", again.GetProperty("outcome").GetString());
        Assert.Equal(typed, injector.Plans.Count);
    }

    [Fact]
    public async Task A_late_completion_found_before_its_structured_answer_waits_for_it_and_one_resend_is_delivered()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock));
        // A reconnect's resend finds the call's completion (its rendering) first, and the
        // structured answer written a moment after: one resend reconciles it (Copilot 4479319436).
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        Assert.Equal("typed", Stage(await AnswerResultAsync(ch, FormAnswer, request)));

        Fixture.Append(events, Copilot.ToolDone("q2", second++));
        clock.OnNextWait(() => Fixture.Append(events, Recorded("q2", FormAnswer)));
        var again = await AnswerResultAsync(await OpenAsync(), FormAnswer, request);

        Assert.Equal("delivered", again.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_late_record_whose_completion_never_follows_settles_on_the_one_resend_a_reconnect_makes()
    {
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();
        Assert.Equal("typed", Stage(await AnswerResultAsync(ch, FormAnswer, request)));

        // Recorded at the machine, and the call's completion never written. A client asks once
        // per reconnect: the moment allowed for a completion that might say the call failed is
        // waited out within that one ask.
        Fixture.Append(events, Recorded("q2", FormAnswer));
        var again = await AnswerResultAsync(await OpenAsync(), FormAnswer, request);

        Assert.Equal("delivered", again.GetProperty("outcome").GetString());
    }

    [Fact]
    public async Task A_late_record_of_another_answer_is_recorded_as_such_and_a_resend_never_answers_a_newer_question()
    {
        await AskFormAsync();
        DrawsWords();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        Assert.Equal("typed", Stage(await AnswerResultAsync(ch, FormAnswer, request)));
        var typed = injector.Plans.Count;
        // Answered differently at the machine, then the session asks something new.
        Fixture.Append(events, Recorded("q2", new { pick = "c" }), Copilot.ToolDone("q2", second++), Ask("q3", second++));
        await source.RefreshAsync();

        var again = await AnswerResultAsync(await OpenAsync(), FormAnswer, request);

        Assert.Equal(("unconfirmed", "recorded"), (again.GetProperty("outcome").GetString(), Stage(again)));
        // A resend says only that nothing was typed again; the stage says what the session recorded.
        Assert.Equal(DeliveryReasons.AnswerNotConfirmed, again.GetProperty("reason").GetString());
        Assert.Equal(typed, injector.Plans.Count);
    }

    [Fact]
    public async Task While_agent_ha_bridge_runs_an_answer_is_refused_with_its_reason_and_nothing_is_typed()
    {
        probe.Reason = "agent-ha-bridge is running for this user (AgentBridgeDaemon_x)";
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("refused", probe.Reason), (outcome, reason));
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task Agent_ha_bridge_starting_after_the_request_arrived_still_stops_the_typing()
    {
        // Clear when the request arrives, running by the time the keys would go.
        probe.Answers = new Queue<string?>([null, "agent-ha-bridge is running for this user"]);
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });

        Assert.Equal(("refused", "agent-ha-bridge is running for this user"), (outcome, reason));
        Assert.Empty(injector.Plans);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_yes_or_no_question_whose_default_is_text_is_refused_for_either_answer_and_nothing_is_typed(bool answer)
    {
        // Copilot opens it on its Other row with "yes" typed in: walked from there, Yes recorded No
        // and No reopened Other (#768). The refusal says which field, and why (#812 review).
        Fixture.Append(events, Recorded("q1", new { pick = "a" }), Copilot.ToolDone("q1", second++),
            Copilot.ToolStart("q2", "ask_user", new { message = "Go?", requestedSchema = new { properties = new { ok = new { type = "boolean", @default = "yes" } } } }, second++));
        await source.RefreshAsync();
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { ok = answer }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Equal("\"ok\" has a default that is not Yes or No (a text default opens it on its Other row); answer it at the machine", reason);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task An_invalid_answer_or_a_request_without_a_uuid_is_refused_untyped()
    {
        var ch = await OpenAsync();

        Assert.Equal(("refused", "\"pick\": not one of the choices"), await AnswerAsync(ch, new { pick = "z" }));
        Assert.Equal(("refused", "request must be a UUID"), await AnswerAsync(ch, new { pick = "b" }, request: "7"));
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task Keys_that_may_have_landed_before_the_injector_failed_are_unconfirmed_and_nothing_typed_is_refused()
    {
        var ch = await OpenAsync();

        injector.Result = new InjectionResult(InjectionStatus.Interrupted, "the session's console closed while the answer was being typed");
        var (outcome, reason) = await AnswerAsync(ch, new { pick = "b" });
        Assert.Equal("unconfirmed", outcome);
        Assert.Contains("console closed", reason);
        Assert.DoesNotContain("at the machine", reason);

        // A different question, so the first attempt's outcome is not what comes back; q1 closed
        // first, as a session's own questions are asked one at a time.
        Fixture.Append(events, Copilot.ToolDone("q1", second++), Ask("q2", second++));
        await source.RefreshAsync();
        injector.Result = new InjectionResult(InjectionStatus.NothingTyped, "the session runs as administrator");
        Assert.Equal(("refused", "the session runs as administrator"), await AnswerAsync(ch, new { pick = "b" }, question: "q2"));
    }
    }

    // ---- a form left part answered: finished from where it stopped, or reset (#1123) ----

    static readonly object TwoLists = new { first = new { type = "string", @enum = new[] { "a", "b", "c" } }, second = new { type = "string", @enum = new[] { "a", "b", "c" } } };
    static readonly object TwoListsReordered = new { second = new { type = "string", @enum = new[] { "a", "b", "c" } }, first = new { type = "string", @enum = new[] { "a", "b", "c" } } };
    static readonly object TwoPicked = new { first = "b", second = "c" };
    static readonly string[] TwoNames = ["first", "second"];

    static bool IsEscape(KeyPlan plan) => plan.Sends.Any(s => s.Text == KeyPlan.Escape);

    bool Escaped() { lock (injector.Plans) { return injector.Plans.Any(p => IsEscape(p.Plan)); } }

    // The plans typed after the Esc that reset the form.
    List<KeyPlan> AfterEscape()
    {
        lock (injector.Plans) { return [.. injector.Plans.SkipWhile(p => !IsEscape(p.Plan)).Skip(1).Select(p => p.Plan)]; }
    }

    int EntersAfterEscape() => AfterEscape().Sum(p => p.Sends.Count(s => s.Enter));

    // A two-list form whose first field took its Enter and never moved on, until an Esc cancels
    // it; then the prompt, until the session asks again (asked), when the form is drawn afresh
    // and answered field by field from the keys after the Esc.
    List<string> StuckScreen(Func<bool> asked)
    {
        if (!Escaped()) { return Framed("Tell me", TwoNames, 0, ["Field: first", .. Input("")]); }
        if (!asked()) { return ["> "]; }
        var field = EntersAfterEscape();
        return field >= TwoNames.Length ? ["(sent)"] : Framed("Tell me", TwoNames, field, [$"Field: {TwoNames[field]}", .. Input("")]);
    }

    // The first pass logs this as it stops with a field held before its Enter, just before it waits to resume.
    bool FirstPassStopped() { lock (logged) { return logged.Any(l => l.Contains("held before its Enter", StringComparison.Ordinal)); } }

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task A_part_answered_form_is_finished_from_the_field_it_stopped_at_once_the_screen_shows_it_there_again()
    {
        Serve(Answerer(resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        // A permission prompt drawn over the form once its first field took its Enter, gone again
        // once the first pass has stopped there, the form part answered. Not a clock: under load a
        // fixed delay could end before the first pass gave up, and it would type on, never resuming.
        injector.OnInject = () =>
        {
            if (Enters() == 2) { Fixture.Append(events, Recorded("q2", TwoPicked)); }
        };
        injector.Screen = () => Enters() >= 1 && !FirstPassStopped() ? PermissionPrompt : FieldsScreen(TwoNames);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        // Each field's keys and its Enter once, the second's only once the form showed it, and no Esc.
        Assert.Equal(2, Enters());
        Assert.Equal(4, injector.Plans.Count);
        Assert.False(Escaped());
        Assert.Contains("resume=resumed resumes=1", await AttemptLineAsync());
    }

    [Fact]
    public async Task Words_typed_but_not_submitted_get_only_their_Enter_on_resume_and_are_never_typed_again()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFormAsync();
        // A busy CLI draws the words well after WordsWait: the first pass leaves them without
        // their Enter, and the resume finds them there.
        var drawAt = DateTime.MaxValue;
        injector.OnInject = () =>
        {
            if (injector.Plans[^1].Plan.Sends.Any(s => s.Text == Feedback)) { drawAt = clock.GetUtcNow().UtcDateTime.AddMilliseconds(1000); }
            if (Enters() == 2) { Fixture.Append(events, Recorded("q2", FormAnswer)); }
        };
        injector.Screen = () => FormScreen(Picked(), WordsTyped() && clock.GetUtcNow().UtcDateTime >= drawAt, moved: Moved());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Single(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
        Assert.True(HasEnterOnly(injector.Plans[^1].Plan));
        Assert.Equal(2, Enters());
        Assert.Contains("resume=resumed resumes=1", await AttemptLineAsync());
    }

    [Fact]
    public async Task A_part_answered_form_gets_no_keys_while_the_screen_shows_something_else_and_is_not_reset()
    {
        Serve(Answerer(resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        injector.Screen = () => Enters() >= 1 ? PermissionPrompt : FieldsScreen(TwoNames);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Contains("only the form's first 1 of 2 fields were answered (\"first\"); the rest were not typed", result.GetProperty("reason").GetString());
        // The first field's keys and its Enter, then nothing: none of the second's, and no Esc.
        Assert.Equal(2, injector.Attempts.Count);
        Assert.Contains("resume=held resumes=0", await AttemptLineAsync());
        // The resume never even tried the screen (Showing): only the first pass gave up on it.
        Assert.True(GaveUp() <= 1, $"gave up on the screen {GaveUp()} times");
    }
    }

    // How often the host gave up on the screen as not the form at the field its keys were for.
    int GaveUp() { lock (logged) { return logged.Count(m => m.Contains("is not the form at its next field", StringComparison.Ordinal)); } }

    public sealed partial class Late : AnswerFlowTests
    {
    [Theory]
    // Another form at resume time, with the same field names at the same field: its question
    // says something else, or it asks one field more. Nothing goes into it, not even the Esc.
    [InlineData("Tell me something else", 2)]
    [InlineData("Tell me", 3)]
    public async Task A_part_answered_form_gets_no_keys_while_another_form_with_the_same_fields_is_on_screen(string message, int count)
    {
        Serve(Answerer(resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        string[] labels = count == 3 ? [.. TwoNames, "third"] : TwoNames;
        injector.Screen = () => Enters() >= 1 ? Framed(message, labels, 1, ["Field: second", .. Input("")]) : FieldsScreen(TwoNames);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Equal(2, injector.Attempts.Count);
        Assert.False(Escaped());
        Assert.Contains("resume=held resumes=0", await AttemptLineAsync());
        Assert.True(GaveUp() <= 1, $"gave up on the screen {GaveUp()} times");
    }

    [Fact]
    public async Task A_first_field_already_showing_words_typed_at_the_machine_is_refused_with_nothing_typed()
    {
        // Keys typed into a box add to what is in it: a local "9" and the answer's "0" would be
        // submitted as "90" (#1123 review).
        await AskDataAsync();
        injector.Screen = () => DataScreen("9");
        var ch = await OpenAsync();

        var (outcome, reason) = await AnswerAsync(ch, new { data = "0" }, question: "q2");

        Assert.Equal("refused", outcome);
        Assert.Contains("already shows something typed into it at the machine", reason);
        Assert.Empty(injector.Attempts);
    }

    [Theory]
    // Spaces typed at the machine into an empty box do not show on a screen read (its rows are
    // trimmed), so the box reads as untouched; once the answer's words follow them they do, and
    // the words' Enter is not pressed: " 0" is not "0" (#1123 review, Sol on 0f12d819). The CLI
    // records a number box as Number(text), which ignores the spaces, but it is held the same.
    [InlineData(false)]
    [InlineData(true)]
    public async Task Words_typed_after_spaces_left_in_an_empty_box_at_the_machine_get_no_Enter(bool number)
    {
        object answer = number ? new { n = 7 } : new { data = "7" };
        if (number) { await AskFieldsAsync(new { n = new { type = "integer" } }, 1, answer); }
        else { await AskDataAsync(); }
        bool Typed() => injector.Plans.Any(p => p.Plan.Sends.Any(s => s.Text == "7"));
        injector.Screen = () => number
            ? Framed("Tell me", ["n"], 0, ["Field: n", .. Input(Typed() ? "  7" : "  ")], colon: false)
            : DataScreen(Typed() ? "  7" : "  ");
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        Assert.Equal(("unconfirmed", "typed"), (result.GetProperty("outcome").GetString(), Stage(result)));
        Assert.Equal(0, Enters());
        Assert.Single(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == "7"));
        lock (logged) { Assert.Contains(logged, m => m.Contains("do not start its field's input", StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task A_next_field_already_showing_words_typed_at_the_machine_gets_none_of_the_answers_words()
    {
        await AskFormAsync();
        injector.Screen = () => Picked()
            ? Framed("Approve the mark?", ["pick", "Feedback (optional)"], 1, [.. Input("9")], colon: false)
            : FormScreen(false, false, moved: Moved());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Equal(1, Enters());
        Assert.DoesNotContain(injector.Attempts, p => p.Sends.Any(s => s.Text == Feedback));
        lock (logged) { Assert.Contains(logged, m => m.Contains("is not as it opens", StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task A_form_resumed_between_fields_types_nothing_into_a_next_field_typed_into_at_the_machine_meanwhile_and_presses_no_Esc()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFormAsync();
        // A permission prompt drawn over the form once the list took its Enter, so the first pass
        // stops between fields; gone again, the text field shows a "9" typed at the machine.
        DateTime? back = null;
        injector.OnInject = () => { if (Enters() == 1) { back ??= clock.GetUtcNow().UtcDateTime.AddMilliseconds(800); } };
        injector.Screen = () => !Picked() ? FormScreen(false, false, moved: Moved())
            : back is { } b && clock.GetUtcNow().UtcDateTime < b ? PermissionPrompt
            : Framed("Approve the mark?", ["pick", "Feedback (optional)"], 1, [.. Input("9")], colon: false);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        // The list's keys and Enter, then never the words (which would make "9..."), and no Esc:
        // none of the answer is in the box, and an Esc would cancel the choice with the form.
        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Contains("cancelled nothing", result.GetProperty("reason").GetString());
        Assert.Equal(1, Enters());
        Assert.DoesNotContain(injector.Attempts, p => p.Sends.Any(s => s.Text == Feedback));
        Assert.False(Escaped());
        Assert.Contains("resume=left resumes=0", await AttemptLineAsync());
    }

    [Fact]
    public async Task A_part_answered_form_is_not_reset_by_an_Esc_where_its_hints_say_esc_clear()
    {
        // On Copilot CLI 1.0.106 a text field holding words says "esc clear", and Esc there
        // would only empty the field, not cancel the form. The answer's words were typed and
        // then edited at the machine, so their Enter never goes; no Esc goes either (#1123).
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFormAsync();
        const string edited = "The middle bar does not connect all the way";
        var drawAt = DateTime.MaxValue;
        injector.OnInject = () =>
        {
            if (injector.Plans[^1].Plan.Sends.Any(s => s.Text == Feedback)) { drawAt = clock.GetUtcNow().UtcDateTime.AddMilliseconds(1000); }
        };
        injector.Screen = () => WordsTyped() && clock.GetUtcNow().UtcDateTime >= drawAt
            ? [.. Framed("Approve the mark?", ["pick", "Feedback (optional)"], 1, [.. Input(edited)], colon: false)
                .Select(r => r.Replace("esc cancel", "esc clear", StringComparison.Ordinal))]
            : FormScreen(Picked(), false, moved: Moved());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Equal(1, Enters());
        Assert.Single(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
        Assert.False(Escaped());
        Assert.Contains("resume=held resumes=0", await AttemptLineAsync());
        lock (logged) { Assert.Contains(logged, m => m.Contains("esc would only clear a field", StringComparison.Ordinal)); }
    }

    [Fact]
    public async Task A_form_stopped_after_every_field_is_resumed_at_most_three_times_and_then_left_with_no_Esc()
    {
        // Each field's Enter brings a permission prompt that stays until the host gives up on the
        // screen: every pass types one field and stops.
        Serve(Answerer(resume: true, resumeWait: TimeSpan.FromSeconds(20)));
        string[] names = ["f1", "f2", "f3", "f4", "f5"];
        var list = new { type = "string", @enum = new[] { "a", "b", "c" } };
        var answer = new { f1 = "b", f2 = "b", f3 = "b", f4 = "b", f5 = "b" };
        await AskFieldsAsync(new { f1 = list, f2 = list, f3 = list, f4 = list, f5 = list }, 5, answer);
        injector.Screen = () => Enters() > GaveUp() ? PermissionPrompt : FieldsScreen(names);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, answer, Guid.NewGuid().ToString());

        // The first pass and three resumes, a field each; never the fifth field, and no Esc: the
        // form shows the fifth with nothing of the answer in it, and an Esc would cancel all four
        // the session took (#1123).
        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Contains("entered \"f1\", \"f2\", \"f3\", \"f4\" but typed nothing into \"f5\"", result.GetProperty("reason").GetString());
        Assert.False(Escaped());
        Assert.Equal(4, Enters());
        Assert.Contains("resume=left resumes=3", await AttemptLineAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_form_answered_afresh_that_stops_again_is_never_reset_a_second_time(bool observeAfterResult)
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        // Asked again, the form is stuck at its first field once more.
        var asked = false;
        injector.Screen = () => !Escaped() || asked ? Framed("Tell me", TwoNames, 0, ["Field: first", .. Input("")]) : new List<string> { "> " };
        // Record the CLI's response before Esc completes, independently of the test observer.
        injector.OnInjectAsync = async () =>
        {
            if (!IsEscape(injector.Plans[^1].Plan)) { return; }
            Fixture.Append(events, Copilot.ToolDone("q2", second++), Copilot.ToolStart("q3", "ask_user", new { message = "Tell me", requestedSchema = new { properties = TwoLists } }, second++));
            asked = true;
            await source.RefreshAsync();
        };
        var ch = await OpenAsync();

        var answering = AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());
        // A loaded runner may not schedule the observer until the reset budget has elapsed.
        if (observeAfterResult) { await answering; }
        await Wait.UntilAsync(() => Escaped(), "the Esc that resets the form", Patience);
        var result = await answering;

        // One Esc; the question asked again gets its first field's keys and Enter, and then is
        // left as the redo's own wait leaves it, logged as what became of the redo.
        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Single(injector.Plans, p => IsEscape(p.Plan));
        Assert.Equal(1, EntersAfterEscape());
        Assert.Contains("resume=redone-held", await AttemptLineAsync());
    }

    [Fact]
    public async Task A_question_asked_again_before_the_reset_one_is_closed_gets_nothing_typed()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        var asked = false;
        injector.Screen = () => StuckScreen(() => asked);
        injector.OnInjectAsync = async () =>
        {
            if (!IsEscape(injector.Plans[^1].Plan)) { return; }
            // The same question under a new call id, the old call never closed: the Esc is not known
            // to have cancelled it, so the answer is not typed into the new one.
            Fixture.Append(events, Copilot.ToolStart("q3", "ask_user", new { message = "Tell me", requestedSchema = new { properties = TwoLists } }, second++));
            asked = true;
            await source.RefreshAsync();
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Empty(AfterEscape());
        Assert.Contains("resume=uncancelled", await AttemptLineAsync());
    }

    [Theory]
    // The prompt recorded in the transcript and the session listed again (Codex review on
    // a174e20b): a main agent's approval is then listed as the session's question, a helper's
    // leaves the form listed as answered at the machine. Either way the form is still asked,
    // under the prompt, and is resumed once the prompt is answered.
    [InlineData(null)]
    [InlineData("helper")]
    public async Task A_part_answered_form_waits_out_a_recorded_permission_prompt_and_is_finished_after_it(string? agent)
    {
        await using var clock = new PollClock();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The typing slot, held by the test while it answers the prompt, so that no read of the
        // recovery's falls between the transcript saying so and the listing being refreshed.
        var gate = new DeliveryGate();
        Serve(Answerer(time: clock, resume: true, resumeWait: TimeSpan.FromSeconds(30), gate: gate,
            onLog: m =>
            {
                if (!held.Task.IsCompleted && m.Contains("held before its Enter", StringComparison.Ordinal))
                {
                    clock.Freeze();
                    held.TrySetResult();
                }
            }));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        // The prompt is recorded once only (the first Enter); showing is what the screen draws, and
        // is cleared when the prompt is answered, so the resume's own keys record nothing more.
        var injected = false;
        var showing = false;
        injector.OnInject = () =>
        {
            if (!injected && Enters() == 1)
            {
                injected = true;
                Fixture.Append(events, Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, second++, agent),
                    Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], second++, agent));
                showing = true;
            }
            if (Enters() == 2) { Fixture.Append(events, Recorded("q2", TwoPicked)); }
        };
        injector.Screen = () => showing ? PermissionPrompt : FieldsScreen(TwoNames);
        var ch = await OpenAsync();

        var answering = AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());
        try
        {
            // Keep the recovery budget still until the test has observed it and answered the prompt.
            await held.Task.WaitAsync(Patience);
            await source.RefreshAsync();
            Assert.True(source.Get(Id)?.Question is { Id: not "q2" } or { AnswerAtMachine: true });
            // Several of the recovery's reads made since the listing changed, and still waiting
            // (before #1152, the first of them gave the form up as gone).
            var checks = probe.Checks;
            await Wait.UntilAsync(() => probe.Checks >= checks + 3 || answering.IsCompleted, "the recovery reading the session again", Patience);
            Assert.False(answering.IsCompleted);
            // Answered at the machine: the form is listed again, and the rest of it goes.
            await gate.WaitToTypeAsync();
            try
            {
                Fixture.Append(events, Copilot.PermissionDone("r1", "c9", "approved", second++), Copilot.ToolDone("c9", second++));
                showing = false;
                await source.RefreshAsync();
            }
            finally { gate.DoneTyping(); }
        }
        finally { clock.Run(); }
        var result = await answering;

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        Assert.Equal(2, Enters());
        Assert.False(Escaped());
        Assert.Contains("resume=resumed resumes=1", await AttemptLineAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_reset_form_asked_again_exactly_is_answered_afresh_once_for_the_same_card(bool observeAfterResult)
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        var asked = false;
        var reset = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        injector.Screen = () => StuckScreen(() => asked);
        injector.OnInject = () => { if (EntersAfterEscape() == 2) { Fixture.Append(events, Recorded("q3", TwoPicked)); } };
        // The CLI takes Esc before injection completes, not when a test observer next runs.
        injector.OnInjectAsync = async () =>
        {
            if (!IsEscape(injector.Plans[^1].Plan)) { return; }
            Assert.Equal(0, EntersAfterEscape());
            Fixture.Append(events, Copilot.ToolDone("q2", second++), Copilot.ToolStart("q3", "ask_user", new { message = "Tell me", requestedSchema = new { properties = TwoLists } }, second++));
            asked = true;
            await source.RefreshAsync();
            reset.SetResult();
        };
        var ch = await OpenAsync();

        var answering = AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());
        if (observeAfterResult) { await answering; }
        await reset.Task.WaitAsync(Patience);
        var result = await answering;

        Assert.Equal("delivered", result.GetProperty("outcome").GetString());
        // One Esc, after the stuck field's keys and Enter; then each field of the question asked
        // again once, its keys and then its Enter.
        Assert.Single(injector.Plans, p => IsEscape(p.Plan));
        Assert.Equal(3, injector.Plans.FindIndex(p => IsEscape(p.Plan)) + 1);
        Assert.Equal(4, AfterEscape().Count);
        Assert.Equal(2, EntersAfterEscape());
        Assert.Contains("resume=redone", await AttemptLineAsync());
    }

    [Theory]
    // Asked something else, or nothing, after the Esc: the card is out of date, and nothing is
    // typed into whatever the session shows next. The same fields in another order are another
    // form (#1123 review): their order is the order the form asks them in.
    [InlineData("Tell me something else", false)]
    [InlineData(null, false)]
    [InlineData("Tell me", true)]
    public async Task A_reset_form_not_asked_again_the_same_retires_its_card_as_out_of_date_with_nothing_typed_after_the_Esc(string? other, bool reordered)
        => await ResetFormAsync(other, reordered);

    [Fact]
    public async Task A_reset_form_is_retired_even_when_the_test_observes_progress_slowly()
        => await ResetFormAsync(null, false, () => Thread.Sleep(200));
    }

    async Task ResetFormAsync(string? other, bool reordered, Action? beforeLook = null)
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        Task UntilState(Func<bool> state, string what) => Wait.UntilAsync(() =>
        {
            // Model a test continuation scheduled infrequently on the loaded Arm runner.
            beforeLook?.Invoke();
            return state();
        }, what, Patience);
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        var asked = false;
        injector.Screen = () => StuckScreen(() => asked);
        // The CLI records Esc before its injection completes, so no reset budget races the test.
        injector.OnInjectAsync = async () =>
        {
            if (!IsEscape(injector.Plans[^1].Plan)) { return; }
            Assert.Empty(AfterEscape());
            Fixture.Append(events, Copilot.ToolDone("q2", second++));
            if (other is not null)
            {
                Fixture.Append(events, Copilot.ToolStart("q3", "ask_user", new { message = other, requestedSchema = new { properties = reordered ? TwoListsReordered : TwoLists } }, second++));
                asked = true;
            }
            await source.RefreshAsync();
        };
        var ch = await OpenAsync();

        var answering = AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());
        await UntilState(() => Escaped(), "the Esc that resets the form");
        Assert.Empty(AfterEscape());
        await UntilState(() => answering.IsCompleted, "the reset form's out-of-date result");
        var result = await answering;

        Assert.Equal("stale", result.GetProperty("outcome").GetString());
        Assert.Contains("this question is out of date", result.GetProperty("reason").GetString());
        Assert.Contains(other is null ? "did not ask it again" : "asked something else since", result.GetProperty("reason").GetString());
        // Said in every client's own words: the answer was never delivered.
        Assert.Equal(AnswerReasons.FormReset, result.GetProperty("code").GetString());
        Assert.Empty(AfterEscape());
        Assert.Contains($"resume={(other is null ? "stale" : "replaced")}", await AttemptLineAsync());
    }

    public sealed partial class Late : AnswerFlowTests
    {
    [Fact]
    public async Task Words_edited_at_the_machine_to_a_different_answer_with_the_same_ending_get_no_Enter_on_resume()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFormAsync();
        // The words typed show only after WordsWait, and by then edited at the machine to say the
        // opposite: the same last characters, not the same answer.
        const string edited = "The middle bar does not connect all the way";
        Assert.Equal(global::AgentBridge.Host.Delivery.Copilot.WordsOnScreen.Tail(Feedback), global::AgentBridge.Host.Delivery.Copilot.WordsOnScreen.Tail(edited));
        var drawAt = DateTime.MaxValue;
        injector.OnInject = () =>
        {
            if (injector.Plans[^1].Plan.Sends.Any(s => s.Text == Feedback)) { drawAt = clock.GetUtcNow().UtcDateTime.AddMilliseconds(1000); }
        };
        injector.Screen = () => WordsTyped() && clock.GetUtcNow().UtcDateTime >= drawAt
            ? Framed("Approve the mark?", ["pick", "Feedback (optional)"], 1, [.. Input(edited)], colon: false)
            : FormScreen(Picked(), false, moved: Moved());
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, FormAnswer, Guid.NewGuid().ToString());

        // The list's Enter alone: the words are typed once and never entered; the form is reset
        // with an Esc, which the session is not seen to take, so it is left for the person.
        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Contains("not seen to close", result.GetProperty("reason").GetString());
        Assert.Equal(1, Enters());
        Assert.Single(injector.Plans, p => p.Plan.Sends.Any(s => s.Text == Feedback));
        Assert.True(Escaped());
        Assert.Empty(AfterEscape());
        Assert.Contains("resume=uncancelled", await AttemptLineAsync());
    }

    [Theory]
    // Leading spaces are read from the column right after the caret, never inferred from the
    // words; a trailing space cannot be seen on a screen read (its padding is trimmed), so words
    // planned with one are never held, and a row showing one after the words is not the words.
    [InlineData(" OK", "OK")]
    [InlineData("OK", " OK")]
    [InlineData("OK ", "OK")]
    [InlineData("OK", "OK ")]
    public void Words_differing_only_by_a_leading_or_trailing_space_are_not_held_by_the_field_for_a_resume_Enter(string planned, string actual)
    {
        var form = global::AgentBridge.Host.Delivery.Copilot.CopilotForm.Read(JsonSerializer.SerializeToElement(new
        {
            message = "Approve the mark?",
            requestedSchema = new
            {
                properties = new { pick = new { type = "string", @enum = new[] { "a", "b", "c" } }, feedback = new { type = "string", title = "Feedback (optional)" } },
                required = new[] { "pick" },
            },
        })).Form!;
        List<string> Shown(string words) => Framed("Approve the mark?", ["pick", "Feedback (optional)"], 1, [.. Input(words)], colon: false);

        Assert.False(global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Holds(Shown(actual), form, 1, planned));
        // The words drawn exactly as planned are held, unless they end in a space nothing shows.
        Assert.Equal(!planned.EndsWith(' '), global::AgentBridge.Host.Delivery.Copilot.CopilotFormScreen.Holds(Shown(planned), form, 1, planned));
    }

    [Fact]
    public async Task A_form_whose_keys_were_cut_short_is_given_the_whole_quiet_wait_before_its_Esc()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        // The second field's keys are cut short partway (Interrupted): it cannot be resumed, but
        // the Esc still waits out ResumeWait (2 s here) for the person or the session.
        long cutShortAt = 0;
        var gap = TimeSpan.Zero;
        injector.Holding = plan =>
        {
            injector.Result = !IsEscape(plan) && !HasEnterOnly(plan) && Enters() == 1
                ? new InjectionResult(InjectionStatus.Interrupted, "cut short")
                : new InjectionResult(InjectionStatus.Typed, "ok");
            if (injector.Result.Status == InjectionStatus.Interrupted) { cutShortAt = clock.GetTimestamp(); }
        };
        injector.OnInjectAsync = async () =>
        {
            if (!IsEscape(injector.Plans[^1].Plan)) { return; }
            gap = clock.GetElapsedTime(cutShortAt);
            Fixture.Append(events, Copilot.ToolDone("q2", second++));
            await source.RefreshAsync();
        };
        injector.Screen = () => Framed("Tell me", TwoNames, Math.Min(Enters(), 1), [$"Field: {TwoNames[Math.Min(Enters(), 1)]}", .. Input("")]);
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());

        Assert.Equal("stale", result.GetProperty("outcome").GetString());
        Assert.Equal(AnswerReasons.FormReset, result.GetProperty("code").GetString());
        // The first list's keys and Enter, the second's keys cut short, then the Esc, no sooner
        // than the wait allows.
        lock (injector.Plans)
        {
            Assert.Equal(3, injector.Plans.FindIndex(p => IsEscape(p.Plan)));
            Assert.DoesNotContain(injector.Plans[2].Plan.Sends, s => s.Enter);
        }
        Assert.True(gap >= TimeSpan.FromSeconds(1.5), $"the Esc went {gap.TotalMilliseconds:0} ms after the keys were cut short");
        Assert.Empty(AfterEscape());
    }

    [Fact]
    public async Task A_reset_form_with_a_permission_prompt_over_it_is_not_retired_as_out_of_date()
    {
        await using var clock = new PollClock();
        Serve(Answerer(time: clock, resume: true));
        await AskFieldsAsync(TwoLists, 2, TwoPicked);
        injector.Screen = () => StuckScreen(() => false);
        injector.OnInjectAsync = async () =>
        {
            if (!IsEscape(injector.Plans[^1].Plan)) { return; }
            // A permission prompt opens over the form, its call never closed: the Esc may have gone
            // to that, and the question is still asked, so it is not out of date.
            Fixture.Append(events, Copilot.ToolStart("c9", "powershell", new { command = "gh pr checks" }, second++, "helper"),
                Copilot.Permission("r1", "c9", Copilot.Prompts["commands"], second++));
            await source.RefreshAsync();
        };
        var ch = await OpenAsync();

        var result = await AnswerResultAsync(ch, TwoPicked, Guid.NewGuid().ToString());

        Assert.Equal("unconfirmed", result.GetProperty("outcome").GetString());
        Assert.Contains("finish it at the machine", result.GetProperty("reason").GetString());
        Assert.DoesNotContain("out of date", result.GetProperty("reason").GetString());
        // Not said to be undelivered: the form may still be answered at the machine.
        Assert.False(result.TryGetProperty("code", out _));
        Assert.Empty(AfterEscape());
        Assert.Contains("resume=uncancelled", await AttemptLineAsync());
    }

    [Fact]
    public async Task An_answer_to_a_question_answered_elsewhere_is_stale_without_the_form_reset_code()
    {
        var ch = await OpenAsync();
        Fixture.Append(events, Recorded("q1", new { pick = "a" }));

        var result = await AnswerResultAsync(ch, new { pick = "b" }, Guid.NewGuid().ToString(), question: "q1");

        // Stale for a reason of its own: nothing was reset, so it is not said to be undelivered.
        Assert.Equal("stale", result.GetProperty("outcome").GetString());
        Assert.False(result.TryGetProperty("code", out _));
        Assert.Empty(injector.Plans);
    }
    }

    sealed class FakeProbe : IAgentHaBridgeProbe
    {
        public string? Reason;
        public Queue<string?>? Answers;
        // Thrown by every check while set: a check that cannot be made.
        public Exception? Fails;

        // How many checks have been made: each of a recovery's reads begins with one.
        public int Checks => Volatile.Read(ref checks);
        int checks;

        public string? Active()
        {
            Interlocked.Increment(ref checks);
            return Fails is { } fails ? throw fails : Answers is { Count: > 0 } queue ? queue.Dequeue() : Reason;
        }
    }

    sealed class NoGuard : ITargetGuard
    {
        public string? Refuse(int processId) => null;
    }

    sealed class FakeInjector : IConsoleInjector
    {
        public readonly List<(int Pid, KeyPlan Plan)> Plans = [];
        public Action? OnInject;
        public Func<Task>? OnInjectAsync;
        public Task Gate = Task.CompletedTask;
        public InjectionResult Result = new(InjectionStatus.Typed, "ok");
        // The session's screen as the CLI draws it, or null for a host that cannot read it.
        public Func<IReadOnlyList<string>?> Screen = () => null;
        // Where the console's cursor is in that screen, or null for a read that gives none.
        public Func<ScreenCell?> Cursor = () => null;
        // When each plan went, and when the screen was first seen showing what Shows names.
        public readonly List<DateTime> At = [];
        public string? Shows;
        public DateTime? SeenAt;

        // Plans the worker would have refused before their first key, as WorkerInjector does: one
        // whose question was no longer held once it had the typing slot (KeyPlan.Proceed), or one
        // held to rows (KeySend.Expect) the screen no longer reads. Not in Plans: nothing of them
        // was typed.
        public readonly List<KeyPlan> Refused = [];
        // Every plan handed to the injector, typed or not, in the order it arrived.
        public readonly List<KeyPlan> Attempts = [];
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TimeProvider Time = TimeProvider.System;
        // Runs once a plan has the typing slot, before the worker's last checks.
        public Action<KeyPlan>? Holding;
        // Runs once each of a plan's sends has gone, before the next one's checks.
        public Action<KeyPlan, int>? Sent;

        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            lock (Plans) { Attempts.Add(plan); }
            Started.TrySetResult();
            await Gate;
            Holding?.Invoke(plan);
            // The worker's checks, in its order: the question once it holds the slot, then, for
            // each send, the screen as it reads in the same attach just before that send's first
            // key: its rows (Expect), read as the worker reads them, and what its Checks say,
            // blank rows under them included (#510 review, Copilot 4478363609). Plans holds only
            // what got past them, so the screen read here is still the one before this plan's keys.
            string? refusal = plan.Proceed?.Invoke() is { } stop ? $"stopped before typing: {stop}" : null;
            for (var i = 0; refusal is null && i < plan.Sends.Count; i++)
            {
                var send = plan.Sends[i];
                if ((send.Expect is { Count: > 0 } || send.Checks is { Count: > 0 })
                    && (Screen() is not { } screen
                        || (send.Expect ?? []).Any(e => e.Row >= screen.Count || Worker.Read(screen[e.Row]) != Worker.Read(e.Text))
                        || (send.Checks ?? []).Any(c => !c.Passes([.. screen.Select(Worker.Read)], Cursor()))))
                {
                    if (i > 0) { return new InjectionResult(InjectionStatus.Interrupted, AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChangedPartway); }
                    refusal = AgentBridge.Host.Delivery.Windows.WorkerInjector.ScreenChanged;
                    break;
                }
                Sent?.Invoke(plan, i);
            }
            if (refusal is not null)
            {
                lock (Plans) { Refused.Add(plan); }
                return new InjectionResult(InjectionStatus.NothingTyped, refusal);
            }
            lock (Plans) { Plans.Add((processId, plan)); At.Add(Time.GetUtcNow().UtcDateTime); }
            if (Result.Status == InjectionStatus.Typed)
            {
                OnInject?.Invoke();
                if (OnInjectAsync is { } injected) { await injected(); }
            }
            return Result;
        }

        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default)
        {
            var rows = Screen();
            if (rows is not null && Shows is not null && SeenAt is null && string.Concat(rows).Contains(Shows, StringComparison.Ordinal)) { SeenAt = Time.GetUtcNow().UtcDateTime; }
            return Task.FromResult(new ConsoleScreen(rows, rows is null ? "this host cannot read the session's screen" : null) { Cursor = rows is null ? null : Cursor() });
        }
    }
}
