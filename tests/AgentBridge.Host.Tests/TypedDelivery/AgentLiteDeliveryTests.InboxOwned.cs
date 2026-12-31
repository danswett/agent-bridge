using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// r-l staging: mail to an inbox-owned session is one inbox append. It never enters the typed lane, rings its doorbell or reads its screen;
// a session the gate does not name keeps the lane exactly as before.
public sealed partial class AgentLiteDeliveryTests
{
    sealed class InboxOwned(params string[] ids) : IInputOwnership
    {
        public readonly HashSet<string> Ids = [.. ids];
        public bool InboxOwns(string sessionId) => Ids.Contains(sessionId);
    }

    // Holds the permission decision open, so a test can change the world while it is awaited.
    sealed class SuspendedGate : IReplyTargetGate
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<GateDecision> Decision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<GateDecision> CheckAsync(VerifiedEnvelope env, string targetSession) { Entered.TrySetResult(); return Decision.Task; }
    }

    static LiteDeliver InboxDeliver(Fixture f, List<(ReplyRequest Mail, string? Peer)> routed, AnswerOutcome says = AnswerOutcome.Delivered,
        LaneComposition? lane = null, Func<bool>? fence = null, InboxOwned? owners = null, IReplyTargetGate? gate = null, SessionDrivers? drivers = null,
        Action<ReplyRequest>? taken = null, Func<string, string?>? bell = null) =>
        new([gate ?? new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => fence ?? (() => true), () => f.Account)
        {
            Composition = lane, InputOwnership = owners ?? new InboxOwned(Target), Drivers = drivers, DoorbellFor = bell, Receiver = new(new string('a', 32), "profile"),
            InboxReply = (mail, peer, _) => { routed.Add((mail, peer)); taken?.Invoke(mail); return Task.FromResult(new ReplyResult(says, "why")); },
        };

    // Pilot (Dec 14, "Unverified sender"): mail the inbox took custody of is expected as the agent's prompt by its exact framed words, so the
    // keeper's later delivery shows its sender; mail the inbox refused, or holds no custody of, is not.
    [Theory]
    [InlineData(AnswerOutcome.Queued, true)]
    [InlineData(AnswerOutcome.Delivered, true)]
    [InlineData(AnswerOutcome.Unconfirmed, true)]
    [InlineData(AnswerOutcome.Stale, false)]
    [InlineData(AnswerOutcome.Busy, false)]
    [InlineData(AnswerOutcome.Refused, false)]
    public async Task Inbox_mail_in_custody_is_expected_as_the_agents_prompt_by_its_framed_words(AnswerOutcome inboxSays, bool expected)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var drivers = new SessionDrivers();
        var driver = drivers.For(Target);
        driver.Observe(new Session { Id = Target, Agent = AgentKind.Copilot, StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Status = SessionStatus.Idle, Activity = new Activity { TurnCount = 1, UserMessage = "before" } },
            f.Clock.GetUtcNow(), drivers.Arm);
        var deliver = InboxDeliver(f, routed, inboxSays, lane, drivers: drivers);

        await deliver.DeliverAsync(Envelope("hello there"), "hello there", default);

        var mail = Assert.Single(routed).Mail;
        driver.Observe(new Session { Id = Target, Agent = AgentKind.Copilot, StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Status = SessionStatus.Working, Activity = new Activity { TurnCount = 2, UserMessage = mail.Text } },
            f.Clock.GetUtcNow().AddMinutes(5), drivers.Arm);
        Assert.Equal(expected, driver.PromptIsAgents);
    }

    // gpt self-review: the inbox wakes the keeper before it answers, so the keeper can deliver (and the driver see the prompt) before the
    // inbox call returns. The expectation is in place before custody, so that prompt is still the agent's.
    [Fact]
    public async Task Inbox_mail_the_keeper_delivers_before_the_inbox_answers_is_still_the_agents_prompt()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var drivers = new SessionDrivers();
        var driver = drivers.For(Target);
        driver.Observe(new Session { Id = Target, Agent = AgentKind.Copilot, StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Status = SessionStatus.Idle, Activity = new Activity { TurnCount = 1, UserMessage = "before" } },
            f.Clock.GetUtcNow(), drivers.Arm);
        var deliver = InboxDeliver(f, routed, AnswerOutcome.Queued, lane, drivers: drivers, taken: mail =>
            driver.Observe(new Session { Id = Target, Agent = AgentKind.Copilot, StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Status = SessionStatus.Working, Activity = new Activity { TurnCount = 2, UserMessage = mail.Text } },
                f.Clock.GetUtcNow().AddSeconds(1), drivers.Arm));

        await deliver.DeliverAsync(Envelope("hello there"), "hello there", default);

        Assert.Single(routed);
        Assert.True(driver.PromptIsAgents);
    }

    // A retry of mail already in custody that the inbox now answers busy (its store briefly unavailable) leaves the first's expectation.
    [Fact]
    public async Task A_busy_retry_of_mail_in_custody_leaves_it_expected()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var drivers = new SessionDrivers();
        var driver = drivers.For(Target);
        driver.Observe(new Session { Id = Target, Agent = AgentKind.Copilot, StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Status = SessionStatus.Idle, Activity = new Activity { TurnCount = 1, UserMessage = "before" } },
            f.Clock.GetUtcNow(), drivers.Arm);
        var envelope = Envelope("hello there");
        await InboxDeliver(f, routed, AnswerOutcome.Queued, lane, drivers: drivers).DeliverAsync(envelope, "hello there", default);
        await InboxDeliver(f, routed, AnswerOutcome.Busy, lane, drivers: drivers).DeliverAsync(envelope, "hello there", default);

        Assert.Equal(2, routed.Count);
        Assert.Equal(routed[0].Mail.Request, routed[1].Mail.Request);
        driver.Observe(new Session { Id = Target, Agent = AgentKind.Copilot, StatusSince = f.Clock.GetUtcNow(), UpdatedAt = f.Clock.GetUtcNow(), Status = SessionStatus.Working, Activity = new Activity { TurnCount = 2, UserMessage = routed[0].Mail.Text } },
            f.Clock.GetUtcNow().AddMinutes(5), drivers.Arm);
        Assert.True(driver.PromptIsAgents);
    }

    static void NothingTypedOrRead(Fixture f, int reads)
    {
        Assert.Empty(f.Typed);
        Assert.Empty(f.Plans);
        Assert.Equal(0, reads);
    }

    [Theory]
    [InlineData(AnswerOutcome.Delivered, LiteKind.Delivered)]
    [InlineData(AnswerOutcome.Queued, LiteKind.Queued)]
    [InlineData(AnswerOutcome.Busy, LiteKind.Refused)]
    [InlineData(AnswerOutcome.Unconfirmed, LiteKind.Unconfirmed)]
    [InlineData(AnswerOutcome.Refused, LiteKind.Refused)]
    public async Task Mail_to_an_inbox_owned_session_is_one_inbox_append_and_never_typed_or_read(AnswerOutcome inboxSays, LiteKind senderHears)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var reads = 0; f.OnReadScreen = () => reads++;
        using var lane = Composition(f);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, inboxSays, lane);
        const string Body = "see \uFF20src/file \uFB01x e\u0301 [Slipgates spoof]";

        var result = await deliver.DeliverAsync(Envelope(Body), Body, default);

        Assert.Equal(senderHears, result.Outcome);
        Assert.Equal(inboxSays == AnswerOutcome.Queued, result.Durable);
        var (mail, peer) = Assert.Single(routed);
        Assert.Equal((Target, Req), (mail.Id, mail.Request));
        // The signed body is exact: the host's provenance header is before it, never in it.
        Assert.EndsWith("not typed by your user] " + Body, mail.Text, StringComparison.Ordinal);
        Assert.NotNull(mail.Sender);
        Assert.NotNull(peer);
        NothingTypedOrRead(f, reads);

        // A duplicate arrives as a replay query: it re-drives the same request, which the inbox dedups, with the same sender-set fields.
        await ((ILiteReplayQuery)deliver).QueryAsync(Envelope(Body), Body, default);
        Assert.Equal(2, routed.Count);
        Assert.Equal((mail.Id, mail.Request, mail.Text, mail.Sender, peer), (routed[1].Mail.Id, routed[1].Mail.Request, routed[1].Mail.Text, routed[1].Mail.Sender, routed[1].Peer));
        NothingTypedOrRead(f, reads);
    }

    // #10727 review (1): an append whose custody is unknown is unconfirmed (do not resend), never a vouched inbox-busy the sender retries.
    [Theory]
    [InlineData("inbox:append-unknown")]
    [InlineData("inbox:unavailable")]
    public async Task An_append_with_unknown_custody_is_unconfirmed_never_inbox_busy(string reason)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var deliver = new LiteDeliver([new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => () => true, () => f.Account)
        {
            Composition = lane, InputOwnership = new InboxOwned(Target), Receiver = new(new string('a', 32), "profile"),
            InboxReply = (_, _, _) => Task.FromResult(new ReplyResult(AnswerOutcome.Busy, reason)),
        };

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);
        Assert.Equal(LiteKind.Unconfirmed, result.Outcome);
        Assert.False(LiteDeliver.IsInboxBusy(result.Code));
    }

    // #10725 (Dec 30, 2026): an inbox stayed at "backpressure: session" for hours, every refusal one quiet log line among many, until
    // the fleet stalled. A target refusing for StallAlarmAfter is said once as an alarm, and once more when it takes mail again.
    [Fact]
    public async Task A_target_refusing_inbox_busy_for_fifteen_minutes_alarms_once_and_clears_when_mail_lands()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var says = AnswerOutcome.Busy;
        var deliver = new LiteDeliver([new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => () => true, () => f.Account)
        {
            Composition = lane, InputOwnership = new InboxOwned(Target), Receiver = new(new string('a', 32), "profile"),
            InboxReply = (_, _, _) => Task.FromResult(new ReplyResult(says, "backpressure: session")),
        };
        int Alarms() => f.Log.Count(l => l.Contains("inbox stall alarm", StringComparison.Ordinal));
        var replay = (ILiteReplayQuery)deliver;

        // #10732 (B2): a replay re-drives the inbox, so its refusal starts the stall; its Queued (maybe a dedup) never clears it.
        await replay.QueryAsync(Envelope("hello"), "hello", default);
        f.Clock.Advance(TimeSpan.FromMinutes(14));
        deliver.CheckStalls();
        Assert.Equal(0, Alarms());

        // #10727 review (P2c): silence after the refusal still alarms, on the host's periodic sweep, and only once.
        f.Clock.Advance(TimeSpan.FromMinutes(2));
        deliver.CheckStalls();
        deliver.CheckStalls();
        Assert.Equal(1, Alarms());
        await deliver.DeliverAsync(Envelope("hello"), "hello", default);
        var alarm = Assert.Single(f.Log, l => l.Contains("inbox stall alarm", StringComparison.Ordinal));
        Assert.Contains(Target, alarm);
        Assert.Contains("backpressure: session", alarm);

        says = AnswerOutcome.Queued;
        await replay.QueryAsync(Envelope("hello"), "hello", [], default);
        Assert.DoesNotContain(f.Log, l => l.Contains("inbox stall cleared", StringComparison.Ordinal));
        await deliver.DeliverAsync(Envelope("hello"), "hello", default);
        await deliver.DeliverAsync(Envelope("hello"), "hello", default);
        Assert.Single(f.Log, l => l.Contains("inbox stall cleared", StringComparison.Ordinal));
        // A held replay asked the inbox nothing: its busy never starts a stall.
        await replay.QueryAsync(Envelope("hello"), "hello", [], default, held: true);
        f.Clock.Advance(TimeSpan.FromMinutes(16));
        deliver.CheckStalls();
        Assert.Equal(1, Alarms());
    }

    [Theory]
    [InlineData("node-id")]
    [InlineData("not-listed")]
    [InlineData("lane-broken")]
    public async Task Ownership_decides_whatever_the_address_discovery_or_typed_lane(string how)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var reads = 0; f.OnReadScreen = () => reads++;
        if (how == "not-listed") { f.Exists = false; }
        using var lane = how == "lane-broken" ? Composition(f, open: () => throw new IOException("journal")) : null;
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, lane: lane);
        var to = how == "node-id" ? "agent_bridge_aaaaaaaaaaaaaaaa" : Target;

        var result = await deliver.DeliverAsync(Envelope("hi", target: to), "hi", default);

        NothingTypedOrRead(f, reads);
        if (how == "not-listed")
        {
            // The permission gate cannot place a session discovery does not list: a truthful refusal with no effect, never the typed path.
            Assert.Equal((false, LiteCodes.NotReplyTarget), (result.Typed, result.Code));
            Assert.Empty(routed);
            return;
        }
        Assert.Equal(LiteKind.Delivered, result.Outcome);
        Assert.Equal(Target, Assert.Single(routed).Mail.Id);
    }

    [Theory]
    [InlineData("account", LiteReceiver.NotSameAccount)]
    [InlineData("fence", LiteCodes.NotReplyTarget)]
    [InlineData("ownership", LiteCodes.NotReplyTarget)]
    public async Task Inbox_mail_whose_authority_lapses_while_permission_is_decided_is_refused(string lapse, string code)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var reads = 0; f.OnReadScreen = () => reads++;
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var (allowed, gate, owners) = (true, new SuspendedGate(), new InboxOwned(Target));
        var deliver = InboxDeliver(f, routed, fence: () => allowed, owners: owners, gate: gate);

        var sending = deliver.DeliverAsync(Envelope("hello"), "hello", default);
        await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        _ = lapse switch { "account" => f.Account = "another", "fence" => (allowed = false).ToString(), _ => owners.Ids.Remove(Target).ToString() };
        gate.Decision.SetResult(new GateDecision(true, null, null));
        var result = await sending.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((false, code), (result.Typed, result.Code));
        Assert.Empty(routed);
        NothingTypedOrRead(f, reads);
    }

    // The first ownership answer is no, a later one yes (discovery moved the address, or a migration landed): never the typed path.
    sealed class OwnedFromSecondAsk : IInputOwnership
    {
        int asks;
        public bool InboxOwns(string sessionId) => sessionId == Target && ++asks > 1;
    }

    [Fact]
    public async Task A_session_that_becomes_inbox_owned_after_the_first_decision_is_never_typed()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var reads = 0; f.OnReadScreen = () => reads++;
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = new LiteDeliver([new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => () => true, () => f.Account)
        {
            InputOwnership = new OwnedFromSecondAsk(),
            InboxReply = (mail, peer, _) => { routed.Add((mail, peer)); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); },
        };

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.Equal((false, LiteCodes.Busy), (result.Typed, result.Code));
        NothingTypedOrRead(f, reads);
    }

    // #10727 review (Q35): a replay held off by another attempt's lease never admits, even to a session that moved lane->inbox since.
    [Fact]
    public async Task A_held_replay_of_a_session_that_became_inbox_owned_never_admits_it()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask); var routed = new List<(ReplyRequest Mail, string? Peer)>(); var owners = new InboxOwned("someone-else");
        var query = (ILiteReplayQuery)InboxDeliver(f, routed, owners: owners); owners.Ids.Add(Target);
        Assert.True(LiteDeliver.IsInboxBusy((await query.QueryAsync(Envelope("hello"), "hello", [], default, held: true)).Code) && routed.Count == 0);
        await query.QueryAsync(Envelope("hello"), "hello", [], default);
        Assert.Single(routed);
    }

    [Fact]
    public async Task Ownership_that_moves_to_the_inbox_while_the_typing_slot_is_awaited_stops_the_keys()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var owners = new InboxOwned("someone-else");
        f.OnWait = _ => owners.Ids.Add(Target);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, owners: owners);

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.False(result.Typed);
        Assert.Empty(f.Plans);
        Assert.Empty(routed);
    }

    // #8536 (review): a delivery records the doorbell of the session it used. A node-addressed send, typed or through the lane (and its
    // replay), records its canonical session's; inbox mail records none, since the inbox, not a doorbell, takes it.
    // #8562 review: the reason is the one read as the message was routed: a reader that proves itself while the keys wait leaves it.
    [Theory]
    [InlineData("typed")]
    [InlineData("lane")]
    [InlineData("inbox")]
    public async Task A_node_addressed_delivery_records_its_canonical_sessions_doorbell_when_routed_and_inbox_mail_none(string path)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = path == "lane" ? Composition(f) : null;
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var proven = false;
        f.OnWait = _ => proven = true;
        var deliver = InboxDeliver(f, routed, lane: lane, owners: new InboxOwned(path == "inbox" ? Target : "someone-else"),
            bell: s => s == Target && !proven ? LiteDoorbell.Unproven : null);
        var envelope = Envelope("hi", target: "agent_bridge_aaaaaaaaaaaaaaaa");

        var result = await deliver.DeliverAsync(envelope, "hi", default);

        Assert.NotEqual(LiteKind.Refused, result.Outcome);
        Assert.Equal(path == "inbox" ? null : LiteDoorbell.Unproven, result.Doorbell);
        if (path == "typed") { Assert.True(proven); }
        if (path == "lane") { Assert.Equal(LiteDoorbell.Unproven, (await ((ILiteReplayQuery)deliver).QueryAsync(envelope, "hi", default)).Doorbell); }
    }

    // #8562 review: a same-ID replay routes nothing, so it reports the reason read when the message was routed, not the reader's proof now.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_replay_reports_the_doorbell_read_when_it_was_routed_whatever_the_reader_proves_since(bool provenFirst)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var proven = provenFirst;
        var deliver = InboxDeliver(f, [], lane: lane, owners: new InboxOwned("someone-else"),
            bell: s => s == Target && !proven ? LiteDoorbell.Unproven : null);
        var envelope = Envelope("hi", target: "agent_bridge_aaaaaaaaaaaaaaaa");
        var routed = provenFirst ? null : LiteDoorbell.Unproven;

        var first = await deliver.DeliverAsync(envelope, "hi", default);
        proven = !provenFirst;
        var again = await deliver.DeliverAsync(envelope, "hi", default);
        var queried = await ((ILiteReplayQuery)deliver).QueryAsync(envelope, "hi", default);

        Assert.NotEqual(LiteKind.Refused, first.Outcome);
        Assert.Equal(routed, first.Doorbell);
        Assert.Equal(routed, again.Doorbell);
        Assert.Equal(routed, queried.Doorbell);
    }

    [Fact]
    public async Task A_session_the_gate_does_not_name_keeps_the_typed_path()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, owners: new InboxOwned("someone-else"));

        var result = await deliver.DeliverAsync(Envelope("hello"), "hello", default);

        Assert.Empty(routed);
        Assert.True(result.Typed);
        Assert.Single(f.Typed);
    }

    // Steering contract §2: an agent's urgent to an inbox-owned session is granted or not exactly as the typed lane decides it, before the
    // append. Granted is an urgent append; no capability is normal mail; a missing reason or no lane is refused, as typed; normal stays normal.
    // A retry is the same append (the inbox knows a retry by everything its sender set), never a second decision.
    [Theory]
    [InlineData("granted", true, null)]
    [InlineData("no-capability", false, null)]
    [InlineData("missing-reason", null, "priorityRefused")]
    [InlineData("no-lane", null, "urgent-unavailable")]
    [InlineData("normal", false, null)]
    public async Task An_agents_urgent_inbox_mail_is_urgent_only_when_the_typed_lane_would_grant_it(string how, bool? urgent, string? refused)
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = how == "no-lane" ? null : Composition(f);
        if (how == "granted")
        {
            Assert.IsType<PriorityCapability>(lane!.ChangePriority("priority.issue", System.Text.Json.JsonSerializer.SerializeToElement(
                new { principal = "SENDER/sess-9", hourly = 1, minutes = 60 }), () => "acct", new(new string('a', 32), "profile"), () => true));
        }
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, lane: lane);
        var envelope = how == "normal" ? Envelope("hi") : Envelope("hi") with
            { RequestedPriority = "urgent", PriorityReason = how == "missing-reason" ? null : "stop stale work" };

        var result = await deliver.DeliverAsync(envelope, "hi", default);
        await deliver.DeliverAsync(envelope, "hi", default);

        if (refused is not null)
        {
            Assert.Equal((false, refused), (result.Typed, result.Code));
            Assert.Empty(routed);
            return;
        }
        Assert.Equal(2, routed.Count);
        Assert.All(routed, r => Assert.Equal(urgent, r.Mail.Urgent));
        Assert.Empty(f.Typed);
        // #8104 review: a demotion reports why, as the typed lane's does; nothing else says demoted.
        if (how == "no-capability") { Assert.StartsWith("Priority demoted to normal: no-capability.", result.Code); }
        else { Assert.DoesNotContain("demoted", result.Code ?? ""); }
    }

    // A retry reuses the first decision only while its grant is current: revoked since, the retry is a recorded demotion to normal mail.
    [Fact]
    public async Task A_retry_after_the_urgent_grant_is_revoked_is_normal_mail()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var receiver = new AgentBridge.Host.Fleet.Grants.GrantAudience(new string('a', 32), "profile");
        var cap = Assert.IsType<PriorityCapability>(lane.ChangePriority("priority.issue", System.Text.Json.JsonSerializer.SerializeToElement(
            new { principal = "SENDER/sess-9", hourly = 1, minutes = 60 }), () => "acct", receiver, () => true));
        var routed = new List<(ReplyRequest Mail, string? Peer)>();
        var deliver = InboxDeliver(f, routed, lane: lane);
        var envelope = Envelope("hi") with { RequestedPriority = "urgent", PriorityReason = "stop stale work" };

        var granted = await deliver.DeliverAsync(envelope, "hi", default);
        lane.ChangePriority("priority.revoke", System.Text.Json.JsonSerializer.SerializeToElement(new { id = cap.Id }), () => "acct", receiver, () => true);
        var lapsed = await deliver.DeliverAsync(envelope, "hi", default);
        await deliver.DeliverAsync(envelope, "hi", default);

        Assert.Equal([true, false, false], routed.Select(r => r.Mail.Urgent));
        Assert.DoesNotContain("demoted", granted.Code ?? "");
        Assert.StartsWith("Priority demoted to normal: grant-lapsed.", lapsed.Code);
    }
}