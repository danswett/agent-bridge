using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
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
    bool enabled = true, failSettings;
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

    ReplyService Replier(AttachmentStore? attachments = null, ISessionSource? sessions = null, DeliveryGate? gate = null, bool supported = true, TimeProvider? time = null) => new(gate ?? new DeliveryGate(), sessions ?? source, fixture.Processes, probe, guard, console, new ReplyOptions
    {
        CopilotHome = fixture.CopilotHome,
        PlatformSupported = supported,
        Time = time ?? TimeProvider.System,
        PreRead = false,
        ConfirmTimeout = TimeSpan.FromMilliseconds(100),
        PollInterval = TimeSpan.FromMilliseconds(10),
    }, logs.Add, attachments)
    {
        Mailbox = new(_ => failSettings ? throw new IOException("fixture settings unavailable") : enabled, mailbox),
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
        Assert.All(results, result => Assert.Equal((AnswerOutcome.Unconfirmed, ReplyKeyDisposition.NoKeysSent), (result.Outcome, result.KeyDisposition)));
        Assert.All(results, result => Assert.Null(result.Stage));
        Assert.Equal((request, Peer, source.ProcessOf(Target)), mailbox.Last);
        Assert.Equal((1, 0, 0), (mailbox.Submissions, console.Calls, keys));
    }

    [Theory]
    [InlineData(ReplyIntent.Unknown), InlineData(ReplyIntent.Queueable)]
    [InlineData(ReplyIntent.IdleOnly), InlineData(ReplyIntent.Steer)]
    public async Task Other_ingress_remains_typed_and_replays_its_original_outcome_without_a_mailbox_lookup(ReplyIntent intent)
    {
        var replier = Replier();
        var request = Request() with { IntentSource = () => intent, ClaimGeneration = intent == ReplyIntent.Steer ? Guid.NewGuid() : null };
        var result = await replier.ReplyAsync(request, Peer);
        Assert.Equal(AnswerOutcome.Delivered, result.Outcome);
        mailbox.FailLookup = true;
        Assert.Equal(result, await replier.ReplyAsync(request, Peer));
        Assert.Equal((1, 0, 1), (mailbox.Lookups, mailbox.Submissions, console.Calls));
    }

    [Theory]
    [InlineData(ReplyIntent.Unknown, false), InlineData(ReplyIntent.Unknown, true)]
    [InlineData(ReplyIntent.Queueable, false), InlineData(ReplyIntent.IdleOnly, true)]
    [InlineData(ReplyIntent.Steer, false, "handoff"), InlineData(ReplyIntent.Steer, false, "claim")]
    public async Task A_filed_person_reply_retried_from_other_ingress_is_refused_not_retyped(ReplyIntent intent, bool off, string? internalRetry = null)
    {
        var request = Request();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
        enabled = !off;
        var result = await Replier().ReplyAsync(request with
        {
            IntentSource = () => intent,
            HandoffText = internalRetry == "handoff" ? () => "handoff" : null,
            ClaimGeneration = internalRetry == "claim" ? Guid.NewGuid() : null,
        }, Peer);
        Assert.Equal(AnswerOutcome.Refused, result.Outcome);
        Assert.DoesNotContain("fixture mailbox accepted", result.Reason);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        Assert.Equal((1, 0), (mailbox.Submissions, console.Calls));
    }

    [Theory, InlineData(false), InlineData(true)]
    [InlineData(false, true, false, 16), InlineData(true, false, false, 16)]
    [InlineData(false, true, true), InlineData(false, false, true)]
    public async Task A_receipt_expiring_between_cache_probes_or_retried_after_restart_is_never_retyped_while_off(bool committed, bool unreadable = false, bool restarted = false, int minutes = 14)
    {
        var clock = new FakeTimeProvider(Fixture.T0);
        var replier = Replier(time: clock);
        var request = Request();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await replier.ReplyAsync(request, Peer)).Outcome);
        enabled = false; mailbox.Delivered = committed; mailbox.FailLookup = unreadable;
        clock.Advance(TimeSpan.FromMinutes(minutes));
        clock.AutoAdvanceAmount = TimeSpan.FromMinutes(2);
        var retry = await (restarted ? Replier() : replier).ReplyAsync(request, Peer);
        Assert.Equal((committed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed, ReplyKeyDisposition.NoKeysSent), (retry.Outcome, retry.KeyDisposition));
        Assert.Equal((1, 0), (mailbox.Submissions, console.Calls));
    }

    [Theory]
    [InlineData("question", false), InlineData("question", true)]
    [InlineData("launch", false), InlineData("launch", true)]
    [InlineData("ended", false), InlineData("ended", true)]
    [InlineData("busy", false), InlineData("busy", true)]
    [InlineData("stop", false), InlineData("stop", true)]
    [InlineData("read-only", false), InlineData("read-only", true)]
    [InlineData("platform", false), InlineData("platform", true)]
    public async Task Accepted_receipts_survive_new_delivery_fences_but_unknown_requests_do_not(string fence, bool committed)
    {
        var request = Request();
        await Replier().ReplyAsync(request, Peer);
        mailbox.Delivered = committed;
        var session = source.Get(Target)!;
        if (fence == "question") { session = session with { Question = new() { Id = "q", Kind = QuestionKind.Approval, Message = "approve?", AskedAt = Fixture.T0 } }; }
        var gate = new DeliveryGate();
        if (fence == "busy") { Assert.True(gate.TryClaim(Target, Guid.NewGuid())); }
        using var stop = fence == "stop" ? await gate.PrepareStopAsync(TimeSpan.FromSeconds(1)) : null;
        var replier = Replier(sessions: new ProcessSource(fence == "ended" ? null : session, source.ProcessOf(Target)), gate: gate, supported: fence != "platform");
        if (fence == "launch") { replier.LaunchHeld = _ => "fixture startup question"; }
        if (fence == "read-only") { probe.Reason = "fixture read-only"; }
        var receipt = await replier.ReplyAsync(request, Peer);
        Assert.Equal((committed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed, ReplyKeyDisposition.NoKeysSent), (receipt.Outcome, receipt.KeyDisposition));
        Assert.NotEqual(AnswerOutcome.Unconfirmed, (await replier.ReplyAsync(Request(), Peer)).Outcome);
        Assert.Equal((1, 0), (mailbox.Submissions, console.Calls));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Cached_mailbox_uncertainty_promotes_only_after_a_committed_read_and_never_resubmits(bool lostAcknowledgement)
    {
        mailbox.FailAfterCommit = lostAcknowledgement;
        var request = Request();
        var replier = Replier();
        Assert.Equal(AnswerOutcome.Unconfirmed, (await replier.ReplyAsync(request, Peer)).Outcome);
        Assert.Equal(AnswerOutcome.Unconfirmed, (await replier.ReplyAsync(request, Peer)).Outcome);
        mailbox.Delivered = true;
        enabled = false; replier.LaunchHeld = _ => "fixture startup question";
        var delivered = await replier.ReplyAsync(request, Peer);
        Assert.Equal((AnswerOutcome.Delivered, ReplyKeyDisposition.NoKeysSent), (delivered.Outcome, delivered.KeyDisposition));
        mailbox.FailLookup = true;
        Assert.Equal(delivered, await replier.ReplyAsync(request, Peer));
        Assert.Equal(AnswerOutcome.Refused, (await replier.ReplyAsync(request with { Text = "changed" }, Peer)).Outcome);
        Assert.Equal((1, 0), (mailbox.Submissions, console.Calls));
    }

    [Theory, InlineData(false), InlineData(true)]
    [InlineData(false, "files"), InlineData(false, "clear")]
    [InlineData(false, "files", true), InlineData(true, "clear", true)]
    [InlineData(true, "text", true), InlineData(true, "peer", true)]
    [InlineData(false, "text", true, true), InlineData(false, "peer", true, true)]
    public async Task A_cached_mailbox_reply_refuses_changed_text_or_added_content_without_changing_the_original_outcome(bool turnOff, string change = "text", bool restarted = false, bool lookupFails = false)
    {
        using var store = new AttachmentStore(new() { StagingRoot = Path.Combine(fixture.Root, "staging") }, sweep: false);
        var replier = Replier(attachments: store);
        var request = Request();
        var original = await replier.ReplyAsync(request, Peer);
        enabled = !turnOff;
        var retry = restarted ? Replier(attachments: store) : replier;
        mailbox.FailLookup = lookupFails;
        var collision = await retry.ReplyAsync(change switch { "files" => request with { Attachments = [new() { Id = Guid.NewGuid().ToString("D") }] }, "clear" => request with { Clear = new() { Body = "b", By = "d", Mac = "m" } }, "peer" => request, _ => request with { Text = "different" } }, change == "peer" ? "other-device" : Peer);
        Assert.Equal(lookupFails ? AnswerOutcome.Unconfirmed : AnswerOutcome.Refused, collision.Outcome);
        Assert.DoesNotContain("fixture mailbox accepted", collision.Reason);
        if (restarted && !lookupFails && change is "text" or "peer") { Assert.Equal("fixture collision", collision.Reason); }
        mailbox.FailLookup = false;
        if (restarted) { Assert.Equal(original, await retry.ReplyAsync(request, Peer)); }
        Assert.Equal(original, await replier.ReplyAsync(request, Peer));
        Assert.Equal(restarted ? 4 : 2, mailbox.Lookups);
        Assert.Equal((1, 0), (mailbox.Submissions, console.Calls));
    }

    [Theory]
    [InlineData("submit"), InlineData("commit")]
    [InlineData("lookup"), InlineData("settings")]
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
            Assert.Equal(failure == "lookup" ? AnswerOutcome.Unconfirmed : AnswerOutcome.Refused, (await replier.ReplyAsync(request with { Text = "different" }, Peer)).Outcome);
            Assert.Equal(result, await replier.ReplyAsync(request, Peer));
            Assert.Equal(failure == "lookup" ? 0 : 1, mailbox.Submissions);
        }
        else { Assert.Contains(logs, line => line.Contains("before typing", StringComparison.Ordinal)); }
        Assert.DoesNotContain(logs, line => line.Contains("person's complete reply", StringComparison.Ordinal));
        if (failure == "commit")
        {
            enabled = false;
            Assert.Equal(AnswerOutcome.Unconfirmed, (await Replier().ReplyAsync(request, Peer)).Outcome);
            Assert.Equal((1, 0), (mailbox.Submissions, console.Calls));
        }
    }

    [Theory]
    [InlineData("authorization"), InlineData("target")]
    [InlineData("launch"), InlineData("read-only")]
    [InlineData("missing"), InlineData("pid")]
    [InlineData("start"), InlineData("intent"), InlineData("files"), InlineData("clear")]
    public async Task A_fenced_reply_is_not_submitted_or_typed(string fence)
    {
        using var store = new AttachmentStore(new() { StagingRoot = Path.Combine(fixture.Root, "staging") }, sweep: false);
        var intent = ReplyIntent.Steer;
        var request = Request();
        if (fence == "intent") { request = request with { IntentSource = () => intent }; }
        if (fence == "files") { request = request with { Attachments = [new() { Id = Guid.NewGuid().ToString("D") }] }; }
        if (fence == "clear") { request = request with { ClearConfirmation = _ => null }; }
        var session = source.Get(Target)!;
        var process = fence == "missing" ? null : new SessionProcess(fence == "pid" ? 101 : 100, fence == "start" ? null : Fixture.T0);
        var replier = Replier(attachments: store, sessions: fence is "missing" or "pid" or "start" ? new ProcessSource(session, process) : source);
        if (fence == "authorization") { request = request with { StillCurrent = () => false }; }
        if (fence == "target") { guard.Reason = "fixture target refused"; }
        if (fence == "launch") { replier.LaunchHeld = _ => "fixture startup question"; }
        if (fence == "read-only") { probe.Reason = "fixture read-only"; }
        if (fence == "intent") { replier.LaunchHeld = _ => { intent = ReplyIntent.Unknown; return null; }; }
        var result = await replier.ReplyAsync(request, Peer);
        Assert.Equal(fence is "authorization" or "intent" ? AnswerOutcome.Stale : AnswerOutcome.Refused, result.Outcome);
        Assert.Equal(ReplyKeyDisposition.NoKeysSent, result.KeyDisposition);
        if (fence is "files" or "clear") { Assert.Contains("mailbox replies", result.Reason); }
        Assert.Equal((0, 0), (mailbox.Submissions, console.Calls));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Internal_handoffs_cannot_reenter_the_person_mailbox(bool claim)
    {
        var request = claim ? Request() with { ClaimGeneration = Guid.NewGuid() } : Request() with { HandoffText = () => "doorbell pointer" };
        Assert.Null(new ReplyMailboxRouter(_ => true, mailbox).Route(request, true, source.Get(Target)!, Peer, source, guard));
        Assert.Equal((0, 0), (mailbox.Lookups, mailbox.Submissions));
    }

    sealed class ProcessSource(Session? session, SessionProcess? process) : ISessionSource
    {
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public Session? Get(string id) => id == session?.Id ? session : null;
        public SessionProcess? ProcessOf(string id) => process;
        public IReadOnlyList<Session> Snapshot() => session is null ? [] : [session];
        public SessionList List(string? cursor = null) => new(Snapshot(), Revision);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task StartAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    sealed class Mailbox : IReplyMailboxSubmit
    {
        readonly Dictionary<string, (ReplyRequest Request, string Peer, ReplyResult Result)> known = [];
        public int Lookups, Submissions;
        public bool FailLookup, FailSubmit, FailAfterCommit, Delivered;
        public (ReplyRequest, string, SessionProcess?) Last;
        public ReplyResult? Find(ReplyRequest request, string peer)
        {
            Lookups++;
            if (FailLookup) { throw new IOException("fixture lookup unavailable"); }
            return known.TryGetValue(request.Request, out var saved)
                ? saved.Peer == peer && saved.Request.Id == request.Id && saved.Request.Text == request.Text
                    ? Delivered ? new(AnswerOutcome.Delivered) : saved.Result : new(AnswerOutcome.Refused, "fixture collision")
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
