using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Xunit;

public sealed class ReplyMailboxRouterTests : IAsyncLifetime
{
    const string Target = "22222222-2222-4222-8222-222222222222";
    const string Peer = "person-device";
    readonly Fixture fixture = new();
    readonly Console console = new();
    readonly Probe probe = new();
    readonly Guard guard = new();
    readonly Mailbox mailbox = new();
    readonly List<string> logs = [];
    SessionSource source = null!;
    bool enabled = true;
    bool failSettings;

    public async Task InitializeAsync()
    {
        var events = fixture.CopilotSession(Target, 100);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("done", 3), Copilot.TurnEnd(4));
        fixture.Processes.Run(AgentKind.Copilot, 100);
        source = fixture.Source();
        await source.RefreshAsync();
        console.Typed = words => Fixture.Append(events, Copilot.User(words, 10));
    }

    public async Task DisposeAsync() { await source.DisposeAsync(); fixture.Dispose(); }

    ReplyService Replier(bool wired = true, AttachmentStore? attachments = null) => new(new DeliveryGate(), source, fixture.Processes, probe, guard, console, new ReplyOptions
    {
        CopilotHome = fixture.CopilotHome,
        PlatformSupported = true,
        PreRead = false,
        ConfirmTimeout = TimeSpan.FromMilliseconds(100),
        PollInterval = TimeSpan.FromMilliseconds(10),
    }, logs.Add, attachments)
    {
        Mailbox = wired ? new(_ => failSettings ? throw new IOException("fixture settings unavailable") : enabled, mailbox) : null,
    };

    static ReplyRequest Request() => new()
    {
        Id = Target,
        Request = Guid.NewGuid().ToString("D"),
        Text = "person's complete reply\nsecond line",
        IntentSource = () => ReplyIntent.Steer,
    };

    [Fact]
    public async Task Enabled_person_reply_uses_the_mailbox_seam_once_and_never_types_the_body()
    {
        var replier = Replier();
        var keys = 0;
        var request = Request() with { KeysGoing = () => keys++ };
        var results = await Task.WhenAll(replier.ReplyAsync(request, Peer), replier.ReplyAsync(request, Peer));

        Assert.All(results, result => Assert.Equal(AnswerOutcome.Unconfirmed, result.Outcome));
        Assert.All(results, result => Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition));
        Assert.All(results, result => Assert.Null(result.Stage));
        Assert.Equal(1, mailbox.Submissions);
        Assert.Equal((request, Peer, source.ProcessOf(Target)), mailbox.Last);
        Assert.Equal(0, console.Calls);
        Assert.Equal(0, keys);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Off_or_unwired_keeps_the_existing_typed_reply(bool wired)
    {
        enabled = false;
        var result = await Replier(wired).ReplyAsync(Request(), Peer);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(1, console.Calls);
        Assert.Equal(0, mailbox.Submissions);
    }

    [Theory]
    [InlineData(ReplyIntent.Unknown)]
    [InlineData(ReplyIntent.Queueable)]
    [InlineData(ReplyIntent.IdleOnly)]
    public async Task The_person_router_does_not_intercept_other_ingress_intents(ReplyIntent intent)
    {
        var result = await Replier().ReplyAsync(Request() with { IntentSource = () => intent }, Peer);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(1, mailbox.Lookups);
        Assert.Equal(0, mailbox.Submissions);
        Assert.Equal(1, console.Calls);
    }

    [Theory]
    [InlineData(ReplyIntent.Unknown, false)]
    [InlineData(ReplyIntent.Unknown, true)]
    [InlineData(ReplyIntent.Queueable, false)]
    [InlineData(ReplyIntent.IdleOnly, true)]
    public async Task A_filed_person_reply_retried_without_person_intent_is_refused_not_retyped(ReplyIntent intent, bool off)
    {
        var request = Request();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
        enabled = !off;
        var result = await Replier().ReplyAsync(request with { IntentSource = () => intent }, Peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.DoesNotContain("fixture mailbox accepted", result.Reason);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(1, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_filed_person_reply_retried_as_an_internal_request_is_refused_not_retyped(bool handoff)
    {
        var request = Request();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
        var retry = handoff ? request with { HandoffText = () => "handoff" } : request with { ClaimGeneration = Guid.NewGuid() };
        var result = await Replier().ReplyAsync(retry, Peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.DoesNotContain("fixture mailbox accepted", result.Reason);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(1, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Fact]
    public async Task Person_intent_lost_after_admission_is_refused_not_typed()
    {
        var intent = ReplyIntent.Steer;
        var replier = Replier();
        // Runs in DeliverCoreAsync after admission and just before the router, as a closing channel would.
        replier.LaunchHeld = _ => { intent = ReplyIntent.Unknown; return null; };
        var result = await replier.ReplyAsync(Request() with { IntentSource = () => intent }, Peer);
        Assert.Equal(AnswerOutcome.Stale, result.Outcome);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(0, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remembered_mail_is_not_typed_or_refused_by_a_new_replier_when_the_mode_is_now_off_or_history_unreadable(bool unreadable)
    {
        var request = Request();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
        enabled = false; mailbox.FailLookup = unreadable;
        var retry = await Replier().ReplyAsync(request, Peer);
        Assert.Equal((AnswerOutcome.Unconfirmed, ReplyKeyDisposition.NoKeysSent), (retry.Outcome, retry.KeyDisposition));
        Assert.Equal(1, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_durable_lookup_collision_never_discloses_or_retypes_the_original(bool body)
    {
        var request = Request();
        await Replier().ReplyAsync(request, Peer);
        enabled = false;
        var result = await Replier().ReplyAsync(body ? request with { Text = "different" } : request, body ? Peer : "other-device");
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Equal("fixture collision", result.Reason);
        Assert.Equal(1, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, "files")]
    [InlineData(false, "clear")]
    [InlineData(false, "files", true)]
    [InlineData(true, "clear", true)]
    public async Task A_cached_mailbox_reply_refuses_changed_text_or_added_content_without_changing_the_original_outcome(bool turnOff, string change = "text", bool restarted = false)
    {
        using var store = new AttachmentStore(new() { StagingRoot = Path.Combine(fixture.Root, "staging") }, sweep: false);
        var replier = Replier(attachments: store);
        var request = Request();
        var original = await replier.ReplyAsync(request, Peer);
        enabled = !turnOff;

        var collision = await (restarted ? Replier(attachments: store) : replier).ReplyAsync(change switch { "files" => request with { Attachments = [new() { Id = Guid.NewGuid().ToString("D") }] }, "clear" => request with { Clear = new() { Body = "b", By = "d", Mac = "m" } }, _ => request with { Text = "different" } }, Peer);

        Assert.Equal(AnswerOutcome.Refused, collision.Outcome);
        Assert.DoesNotContain("fixture mailbox accepted", collision.Reason);
        Assert.Equal(original, await replier.ReplyAsync(request, Peer));
        Assert.Equal(restarted ? 2 : 1, mailbox.Lookups);
        Assert.Equal(1, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData("submit")]
    [InlineData("commit")]
    [InlineData("lookup")]
    [InlineData("settings")]
    public async Task Mailbox_or_settings_failures_never_fall_back_to_body_typing(string failure)
    {
        mailbox.FailSubmit = failure == "submit";
        mailbox.FailAfterCommit = failure == "commit";
        mailbox.FailLookup = failure == "lookup";
        failSettings = failure == "settings";
        var request = Request();
        var replier = Replier();
        var result = await replier.ReplyAsync(request, Peer);
        var uncertain = failure is "submit" or "commit" or "lookup";
        Assert.Equal(uncertain ? AnswerOutcome.Unconfirmed : AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal(0, console.Calls);
        if (uncertain)
        {
            Assert.Contains(failure == "lookup" ? "mailbox history could not be checked" : "mailbox acceptance could not be confirmed", result.Reason);
            Assert.Equal(result, await replier.ReplyAsync(request, Peer));
            Assert.Equal(AnswerOutcome.Refused, (await replier.ReplyAsync(request with { Text = "different" }, Peer)).Outcome);
            Assert.Equal(result, await replier.ReplyAsync(request, Peer));
            Assert.Equal(failure == "lookup" ? 0 : 1, mailbox.Submissions);
        }
        else { Assert.Contains(logs, line => line.Contains("before typing", StringComparison.Ordinal)); }
        Assert.DoesNotContain(logs, line => line.Contains("person's complete reply", StringComparison.Ordinal));
        if (failure == "commit")
        {
            enabled = false;
            Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
            Assert.Equal(1, mailbox.Submissions);
            Assert.Equal(0, console.Calls);
        }
    }

    [Theory]
    [InlineData("authorization")]
    [InlineData("target")]
    [InlineData("launch")]
    [InlineData("read-only")]
    public async Task A_fenced_reply_is_not_submitted_or_typed(string fence)
    {
        var request = Request();
        var replier = Replier();
        if (fence == "authorization") { request = request with { StillCurrent = () => false }; }
        if (fence == "target") { guard.Reason = "fixture target refused"; }
        if (fence == "launch") { replier.LaunchHeld = _ => "fixture startup question"; }
        if (fence == "read-only") { probe.Reason = "fixture read-only"; }
        var result = await replier.ReplyAsync(request, Peer);
        Assert.NotEqual(AnswerOutcome.Delivered, result.Outcome);
        Assert.Equal(0, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Enabled_mailbox_does_not_type_an_attachment_or_a_clear_confirmation(bool files)
    {
        using var store = new AttachmentStore(new() { StagingRoot = Path.Combine(fixture.Root, "staging") }, sweep: false);
        var request = files ? Request() with { Attachments = [new() { Id = Guid.NewGuid().ToString("D") }] }
            : Request() with { ClearConfirmation = _ => null };
        var result = await Replier(attachments: store).ReplyAsync(request, Peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.Contains("mailbox replies", result.Reason);
        Assert.Equal(0, mailbox.Submissions);
        Assert.Equal(0, console.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("pid")]
    [InlineData("start")]
    public void The_submit_seam_requires_a_known_matching_process_incarnation(string missing)
    {
        var session = source.Get(Target)!;
        var process = missing == "missing" ? null : new SessionProcess(missing == "pid" ? 101 : 100, missing == "start" ? null : Fixture.T0);
        var result = new ReplyMailboxRouter(_ => true, mailbox).Route(Request(), true, session, Peer, new ProcessSource(session, process), guard);
        Assert.Equal(AnswerOutcome.Refused, result?.Outcome);
        Assert.Equal(0, mailbox.Submissions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Internal_handoffs_cannot_reenter_the_person_mailbox(bool claim)
    {
        var request = claim ? Request() with { ClaimGeneration = Guid.NewGuid() } : Request() with { HandoffText = () => "doorbell pointer" };
        Assert.Null(new ReplyMailboxRouter(_ => true, mailbox).Route(request, true, source.Get(Target)!, Peer, source, guard));
        Assert.Equal(1, mailbox.Lookups);
        Assert.Equal(0, mailbox.Submissions);
    }

    sealed class ProcessSource(Session session, SessionProcess? process) : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public Session? Get(string id) => id == session.Id ? session : null;
        public SessionProcess? ProcessOf(string id) => process;
        public IReadOnlyList<Session> Snapshot() => [session];
        public SessionList List(string? cursor = null) => new([session], Revision);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Mailbox : IReplyMailboxSubmit
    {
        readonly Dictionary<string, (ReplyRequest Request, string Peer, ReplyResult Result)> known = [];
        public int Lookups, Submissions;
        public bool FailLookup, FailSubmit, FailAfterCommit;
        public (ReplyRequest, string, SessionProcess?) Last;
        public ReplyResult? Find(ReplyRequest request, string peer)
        {
            Lookups++;
            if (FailLookup) { throw new IOException("fixture lookup unavailable"); }
            return known.TryGetValue(request.Request, out var saved)
                ? saved.Peer == peer && saved.Request.Id == request.Id && saved.Request.Text == request.Text
                    ? saved.Result : new(AnswerOutcome.Refused, "fixture collision")
                : null;
        }
        public ReplyResult Submit(ReplyRequest request, string peer, SessionProcess incarnation)
        {
            Submissions++;
            Last = (request, peer, incarnation);
            if (FailSubmit) { throw new IOException("fixture journal unavailable"); }
            var result = new ReplyResult(AnswerOutcome.Unconfirmed, "fixture mailbox accepted; awaiting inbox read");
            known.Add(request.Request, (request, peer, result));
            if (FailAfterCommit) { throw new IOException("fixture receipt unavailable after acceptance"); }
            return result;
        }
    }

    sealed class Probe : IAgentHaBridgeProbe { public string? Reason; public string? Active() => Reason; }
    sealed class Guard : ITargetGuard { public string? Reason; public string? Refuse(int processId) => Reason; }
    sealed class Console : IConsoleInjector
    {
        public int Calls;
        public Action<string>? Typed;
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConsoleScreen(
            [
                "\u25CF Done.", "", "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", "\u2503",
                "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580",
                " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab",
            ], null));
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            Calls++;
            Typed?.Invoke(plan.Sends[0].Text);
            return Task.FromResult(new InjectionResult(InjectionStatus.Typed, "fixture"));
        }
    }
}
