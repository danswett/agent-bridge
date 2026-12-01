using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class DeliveryLaneSchedulerTests
{
    static readonly DeliverySender Person = new("person", Owner: true);
    static readonly GrantAudience Receiver = new(new string('a', 32), "profile");
    sealed class BrokenAnchor : IPriorityAnchor
    {
        public byte[] Load() => [0];
        public void Store(byte[] head) => throw new InvalidOperationException("Never reseal refused evidence.");
    }

    sealed class Fake : IDisposable
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly List<byte[]> Disk = [];
        public readonly List<(string Id, string Reason)> Notices = [];
        public readonly List<(string Id, DeliveryNoticeCause Cause)> Causes = [];
        public readonly List<DeliveryHeader> Sent = [];
        public readonly DeliveryGate Gate;
        public readonly DeliveryJournal Journal;
        public readonly DeliveryLaneScheduler Scheduler;
        public (bool? Idle, bool? Empty) Screen = (true, true);
        public Func<Task> Sending = () => Task.CompletedTask;
        public Action? Noticing;
        public bool FailWrite;
        public int? FailAtWrite;
        public int Dispatches;
        public string? LastFrame;
        public bool Active = true;
        public DeliverySender? LastSender;
        public bool LastRequireIdle;
        public ReplyResult DispatchResult = new(AnswerOutcome.Delivered);
        public Fake(IEnumerable<DeliveryJournalRecord>? reservations = null, bool dispatch = false, bool batch = false, bool digest = false)
        {
            Gate = new(Clock);
            Journal = new(new byte[32], b =>
            {
                if (FailWrite || Disk.Count == FailAtWrite) { throw new IOException("full"); }
                Disk.Add(b);
            }, _ => { }, reservations);
            Scheduler = new(Journal, Gate, _ => Screen, async (_, header, _) =>
            {
                Assert.Equal(DeliveryState.Handoff, Journal.State("target", header.Id) ??
                    Journal.State("other", header.Id));
                await Sending();
                Sent.Add(header);
            }, n => { Assert.Equal("system", n.From); Notices.Add((n.Item.Id, n.Reason)); Causes.Add((n.Item.Id, n.Cause)); Noticing?.Invoke(); }, Clock)
            {
                BatchDispatch = batch,
                DigestDispatch = digest,
                Dispatch = dispatch ? async (request, cancellation) =>
                {
                    var attempt = Guid.Parse(request.Request);
                    Assert.True(Gate.TryClaim(request.Id, attempt));
                    await Gate.WaitToTypeAsync(cancellation);
                    try
                    {
                        if (request.StillCurrent?.Invoke() != true) { return new(AnswerOutcome.Refused); }
                        LastSender = request.Sender; LastRequireIdle = request.RequireIdle;
                        var frame = request.HandoffText!();
                        Dispatches++; LastFrame = frame;
                        Sent.AddRange(DeliveryEnvelope.Parse(request.Id, frame, Journal.VerifyHandoff)
                            .Where(e => e.Header is not null).Select(e => e.Header!));
                        await Sending();
                        return DispatchResult;
                    }
                    finally { Gate.DoneTyping(); Gate.Release(request.Id, attempt); }
                } : null,
            };
        }
        public bool Add(string id, DeliveryClass sender = DeliveryClass.Agent, string priority = "normal",
            string session = "target") => Scheduler.Enqueue(session,
                new(sender == DeliveryClass.System ? "system" : sender == DeliveryClass.Owner ? "owner:user" : "agent:user",
                    id, null, Clock.GetUtcNow(), priority, 0), "body " + id, sender);
        public Task<LaneResult> Next(string session = "target") => Scheduler.DeliverNextAsync(session);
        public PriorityCapability Grant(int hourly = 3)
        {
            var cap = new PriorityCapability(Guid.NewGuid(), "agent", new("person", Receiver.Device, "verified-person-proof",
                Clock.GetUtcNow(), new string('b', 64)), Receiver, Clock.GetUtcNow(), Clock.GetUtcNow().AddHours(2), hourly);
            Journal.IssuePriority(cap, Person, Receiver, () => true, Clock.GetUtcNow());
            return cap;
        }
        public DeliveryOfferStatus Urgent(Guid id, string? reason = "stop wrong work") => Scheduler.Offer(id, "target", new("agent"),
            "body", () => true, priority: new("urgent", reason), receiver: Receiver);
        public DeliveryJournalRecord[] Records => Disk.Select(b =>
            JsonSerializer.Deserialize<DeliveryJournalRecord>(b, ProtocolJson.Options)!).ToArray();
        public void Dispose() => Journal.Dispose();
    }

    [Theory]
    [InlineData(false, 51)]
    [InlineData(true, 11)]
    public async Task Busy_lanes_accept_past_the_old_count_limit_and_keep_every_message(bool owner, int count)
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var sender = new DeliverySender("user", Owner: owner);
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        }
        Assert.Empty(f.Notices);
        Assert.Equal(count, f.Records.Count(r => r.State == "enqueued"));
        f.Screen = (true, true);
        foreach (var id in ids)
        {
            Assert.Equal(LaneResult.HandedOff, await f.Next());
            Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", sender).State);
        }
        Assert.Equal(ids.Select(id => id.ToString()), f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task Backlog_tracks_pending_age_and_opaque_senders_and_excludes_handed_off_items()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("same", "First name"), "first", () => true);
        f.Clock.Advance(TimeSpan.FromMinutes(12));
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("same", "New name"), "second", () => true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("same", Owner: true), "owner", () => true);
        f.Scheduler.Offer(Guid.NewGuid(), "other", new("other"), "other", () => true);
        Assert.Equal(new DeliveryBacklog(3, 720, 2, "backingUp"), f.Scheduler.Backlog("target"));
        Assert.Contains("pending (backlog 3, oldest 12.0 min)", f.Scheduler.Query(first, "target", new("same")).Reason);
        Assert.Equal("overloaded", f.Scheduler.Backlog("target", new LaneBacklogThresholds { BackingUpDepth = 2, OverloadedDepth = 3 }).Pressure);
        await f.Next();
        Assert.Equal(new DeliveryBacklog(2, 720, 1, "backingUp"), f.Scheduler.Backlog("target"));
        await f.Next();
        Assert.Equal(DeliveryBacklog.Empty, f.Scheduler.Backlog("target"));
        Assert.Equal(1, f.Scheduler.Backlog("other").Depth);
    }

    [Theory]
    [InlineData(4, 600, "normal")]
    [InlineData(5, 0, "backingUp")]
    [InlineData(14, 1800, "backingUp")]
    [InlineData(15, 0, "overloaded")]
    [InlineData(1, 600.001, "backingUp")]
    [InlineData(1, 1800.001, "overloaded")]
    public void Backlog_uses_inclusive_depth_and_strict_age_thresholds(int depth, double age, string pressure)
    {
        using var f = new Fake(dispatch: true);
        for (var i = 0; i < depth; i++) { f.Scheduler.Offer(Guid.NewGuid(), "target", new("a"), "body", () => true); }
        f.Clock.Advance(TimeSpan.FromSeconds(age));
        Assert.Equal(pressure, f.Scheduler.Backlog("target").Pressure);
    }

    [Fact]
    public async Task Recovered_payload_binding_rejects_changed_authority_fields_before_any_fence_or_key()
    {
        using var original = new Fake(dispatch: true);
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "target", "target", new("a"), "body",
            "account", new(42, original.Clock.GetUtcNow()), original.Clock.GetUtcNow());
        original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved);
        var changed = new[]
        {
            saved with { Account = "different" },
            saved with { Address = "different" },
            saved with { Process = saved.Process with { Id = 43 } },
            saved with { Process = saved.Process with { StartedAt = saved.At.AddSeconds(1) } },
            saved with { At = saved.At.AddTicks(1) },
        };
        foreach (var item in changed)
        {
            using var refused = new Fake(original.Records, dispatch: true);
            var reads = 0;
            refused.Scheduler.Restore([item], _ => { reads++; return (() => true, () => false); });
            Assert.Empty(refused.Scheduler.PendingTargets()); Assert.Equal(0, reads);
            Assert.Equal(DeliveryOfferState.Unconfirmed, refused.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
        }
        using var valid = new Fake(original.Records, dispatch: true);
        valid.Scheduler.Restore([saved], _ => (() => true, () => false));
        valid.Scheduler.Restore([saved], _ => throw new InvalidOperationException("Recovery must be idempotent."));
        Assert.Equal(LaneResult.HandedOff, await valid.Next()); Assert.Single(valid.Sent);
        Assert.False(valid.Scheduler.HasPending(saved.Target));
    }

    [Fact]
    public void Full_payload_reauthentication_never_bypasses_a_refused_recovery_anchor()
    {
        using var original = new Fake(dispatch: true);
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "target", "target", new("a"), "body",
            "account", new(42, original.Clock.GetUtcNow()), original.Clock.GetUtcNow());
        original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved);
        using var refused = new DeliveryJournal(new byte[32], _ => { }, _ => { }, original.Records, new BrokenAnchor());
        Assert.False(refused.RecoverPending(saved, out _));
    }

    [Fact]
    public async Task Recovered_agent_urgent_rechecks_priority_and_waits_as_normal_after_restart()
    {
        using var original = new Fake(dispatch: true); original.Grant();
        var saved = new DeliveryQueueItem(Guid.NewGuid(), "target", "target", new("agent"), "body",
            "account", new(42, original.Clock.GetUtcNow()), original.Clock.GetUtcNow());
        original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true,
            priority: new("urgent", "stop wrong work"), receiver: Receiver, durable: saved);
        using var restarted = new Fake(original.Records, dispatch: true) { Screen = (false, true) };
        restarted.Scheduler.Restore([saved], _ => (() => true, () => false));
        Assert.Equal(LaneResult.Waiting, await restarted.Next()); Assert.Empty(restarted.Sent);
        Assert.Contains(restarted.Records, r => r.State == "demoted" && r.Header.Id == saved.Request.ToString("D"));
        Assert.Throws<InvalidOperationException>(() => restarted.Grant());
        Assert.Equal(LaneResult.Waiting, await restarted.Next()); Assert.Empty(restarted.Sent);
        restarted.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await restarted.Next());
        Assert.Equal("normal", Assert.Single(restarted.Sent).Priority);
    }

    [Fact]
    public void An_unbound_legacy_payload_is_held_unconfirmed_without_guessing_recovery_authority()
    {
        using var original = new Fake(dispatch: true);
        var id = Guid.NewGuid(); original.Add(id.ToString("D"));
        var saved = new DeliveryQueueItem(id, "target", "target", new("user"), "body " + id.ToString("D"),
            "account", new(42, original.Clock.GetUtcNow()), original.Clock.GetUtcNow());
        using var restarted = new Fake(original.Records, dispatch: true);
        restarted.Scheduler.Restore([saved], _ => throw new InvalidOperationException("No binding, no authority lookup."));
        Assert.Empty(restarted.Scheduler.PendingTargets());
        Assert.Equal(DeliveryOfferState.Unconfirmed, restarted.Scheduler.Query(id, "target", saved.Sender).State);
    }

    [Fact]
    public async Task A_backlog_digest_is_system_authenticated_in_the_same_safe_point_submission_without_changing_original_bodies()
    {
        using var f = new Fake(dispatch: true, batch: true, digest: true) { Screen = (false, true) };
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first original", () => true);
        f.Clock.Advance(TimeSpan.FromMinutes(11));
        f.Scheduler.Offer(second, "target", new("b"), "second original", () => true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(2, f.Records.Length); Assert.Null(f.LastFrame);
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        var entries = DeliveryEnvelope.Parse("target", f.LastFrame!, f.Journal.VerifyHandoff).Where(e => e.Header is not null).ToArray();
        Assert.Equal("system", entries[0].Header?.From);
        Assert.Contains("2 queued from 2 senders", entries[0].Text);
        Assert.Contains("oldest 11.0 min", entries[0].Text);
        Assert.Equal(["first original", "second original"], entries.Skip(1).Select(e => e.Text));
        Assert.Equal([first.ToString(), second.ToString()], entries.Skip(1).Select(e => e.Header?.Id));
        Assert.Equal(1, f.Dispatches); Assert.Equal(DeliveryBacklog.Empty, f.Scheduler.Backlog("target"));
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(first, "target", new("a")).State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_digest_shares_the_submission_outcome_and_stays_within_the_framed_byte_budget(bool confirmed)
    {
        using var f = new Fake(dispatch: true, batch: true, digest: true)
        { DispatchResult = new(confirmed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed) };
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        { f.Scheduler.Offer(id, "target", new("a"), new string('\u00E9', Limits.ReplyText / 6), () => true); }
        await f.Next();
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(f.LastFrame!) <= Limits.ReplyText);
        var entries = DeliveryEnvelope.Parse("target", f.LastFrame!, f.Journal.VerifyHandoff).Where(e => e.Header is not null).ToArray();
        Assert.Equal("system", entries[0].Header?.From);
        Assert.Contains("2 messages; 1 remain queued", entries[0].Text);
        Assert.Equal(ids.Take(2).Select(id => id.ToString()), entries.Skip(1).Select(e => e.Header?.Id));
        Assert.Equal(1, f.Scheduler.Backlog("target").Depth);
        Assert.Equal(confirmed ? DeliveryState.Delivered : DeliveryState.Unconfirmed,
            f.Journal.State("target", entries[0].Header!.Id));
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(ids[2], "target", new("a")).State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_near_limit_or_oversized_head_goes_alone_without_an_extra_digest_frame(bool oversized)
    {
        using var f = new Fake(dispatch: true, batch: true, digest: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        var body = new string('x', Limits.ReplyText - (oversized ? 0 : 200));
        f.Scheduler.Offer(first, "target", new("a"), body, () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        await f.Next();
        var entries = DeliveryEnvelope.Parse("target", f.LastFrame!, f.Journal.VerifyHandoff).Where(e => e.Header is not null).ToArray();
        Assert.Single(entries.Select(e => e.Header!.Id));
        Assert.Equal(first.ToString(), entries[0].Header!.Id); Assert.Equal(body, entries[0].Text);
        Assert.Equal(oversized, System.Text.Encoding.UTF8.GetByteCount(f.LastFrame!) > Limits.ReplyText);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(second, "target", new("b")).State);
    }

    [Fact]
    public async Task A_failure_after_only_the_digest_reservation_does_not_consume_original_UUIDs_on_restart()
    {
        using var f = new Fake(dispatch: true, batch: true, digest: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        f.FailAtWrite = f.Disk.Count + 2;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Equal(0, f.Dispatches); Assert.Empty(f.Sent);
        using var restarted = new Fake(f.Records, dispatch: true, batch: true, digest: true);
        Assert.True(restarted.Journal.RecoverPending("target", first, "first", out _));
        Assert.True(restarted.Journal.RecoverPending("target", second, "second", out _));
        var digest = Assert.Single(f.Records, r => r.State == "handoff");
        Assert.Equal("system", digest.Header.From);
        Assert.Equal(DeliveryState.Unconfirmed, restarted.Journal.State("target", digest.Header.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_digest_never_bypasses_the_final_safe_point_and_prefix_fences(bool changedPrefix)
    {
        using var f = new Fake(dispatch: true, batch: true, digest: true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("a"), "first", () => true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("b"), "second", () => true);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        if (changedPrefix) { f.Scheduler.Offer(Guid.NewGuid(), "target", Person, "owner first", () => true); }
        else { f.Screen = (false, true); }
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting); Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.Header.From == "system" || r.State == "handoff");
    }

    [Fact]
    public async Task A_late_owner_reorders_an_urgent_batch_even_when_its_head_does_not_change()
    {
        using var f = new Fake(dispatch: true, batch: true); f.Grant();
        var first = Guid.NewGuid(); var agent = Guid.NewGuid(); var late = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", Person, "first", () => true);
        f.Urgent(agent);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Scheduler.Offer(late, "target", Person, "late owner", () => true);
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting); Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal([first.ToString(), late.ToString(), agent.ToString()], f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task A_batch_rechecks_every_member_after_waiting_and_keeps_unknown_members_pending()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid(); var current = true;
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => current);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next(); current = false; f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting); Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(first.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(second, "target", new("b")).State);
        current = true; await f.Next();
        Assert.Equal([first.ToString(), second.ToString()], f.Sent.Select(h => h.Id));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task One_batch_preserves_each_sender_and_settles_each_UUID_without_replay(bool confirmed)
    {
        using var f = new Fake(dispatch: true, batch: true)
        { DispatchResult = new(confirmed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed) };
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        Assert.Equal(confirmed ? LaneResult.HandedOff : LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(1, f.Dispatches);
        Assert.Equal(["agent:a", "agent:b"], f.Sent.Select(h => h.From));
        Assert.Equal(["q1", "q2"], f.Sent.Select(h => h.Seq));
        Assert.Equal(confirmed ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed, f.Scheduler.Query(first, "target", new("a")).State);
        Assert.Equal(confirmed ? DeliveryOfferState.Delivered : DeliveryOfferState.Unconfirmed, f.Scheduler.Query(second, "target", new("b")).State);
        using var restarted = new Fake(f.Records, dispatch: true, batch: true);
        Assert.False(restarted.Journal.RecoverPending("target", first, "first", out _));
        Assert.False(restarted.Journal.RecoverPending("target", second, "second", out _));
    }

    [Fact]
    public async Task A_batch_bounds_the_UTF8_burst_not_the_accepted_backlog()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        { Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", new("a"), new string('\u00E9', Limits.ReplyText / 6), () => true).State); }
        await f.Next();
        Assert.Equal(ids.Take(2).Select(id => id.ToString()), f.Sent.Select(h => h.Id));
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(f.LastFrame!) <= Limits.ReplyText);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(ids[2], "target", new("a")).State);
        await f.Next(); Assert.Equal(2, f.Dispatches);
        Assert.Equal(ids.Select(id => id.ToString()), f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task A_partial_batch_reservation_failure_sends_no_keys_and_never_replays_reserved_UUIDs()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", new("a"), "first", () => true);
        f.Scheduler.Offer(second, "target", new("b"), "second", () => true);
        f.FailAtWrite = f.Disk.Count + 1;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Equal(0, f.Dispatches); Assert.Empty(f.Sent);
        using var restarted = new Fake(f.Records, dispatch: true, batch: true);
        Assert.False(restarted.Journal.RecoverPending("target", first, "first", out _));
        Assert.True(restarted.Journal.RecoverPending("target", second, "second", out _));
    }

    [Fact]
    public async Task Revocation_tells_the_sender_with_its_own_closed_cause()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid(); var revoked = false;
        f.Scheduler.Offer(id, "target", new("user"), "body", () => true, () => revoked);
        revoked = true;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal((id.ToString(), DeliveryNoticeCause.RevokedAuthority), Assert.Single(f.Causes));
    }

    [Theory]
    [InlineData("throws")]
    [InlineData("journal")]
    [InlineData("result")]
    public async Task A_handoff_that_cannot_be_confirmed_is_told_with_the_unconfirmed_cause(string failure)
    {
        using var f = new Fake(dispatch: true);
        if (failure == "result") { f.DispatchResult = new(AnswerOutcome.Unconfirmed); }
        var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", new("user"), "body", () => true);
        f.Sending = () =>
        {
            if (failure == "throws") { throw new IOException("injector"); }
            f.FailWrite = failure == "journal"; return Task.CompletedTask;
        };
        if (failure == "throws") { await Assert.ThrowsAsync<IOException>(() => f.Next()); }
        else { Assert.Equal(LaneResult.Unconfirmed, await f.Next()); }
        Assert.Equal((id.ToString("D"), DeliveryNoticeCause.Unconfirmed), Assert.Single(f.Causes));
    }

    [Fact]
    public async Task A_confirmed_delivery_raises_no_notice()
    {
        using var f = new Fake(dispatch: true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user"), "body", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Empty(f.Causes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_direct_send_path_tells_an_unconfirmed_handoff_with_the_same_cause(bool throws)
    {
        using var f = new Fake();
        f.Add("direct");
        f.Sending = () =>
        {
            if (throws) { throw new IOException("injector"); }
            f.FailWrite = true; return Task.CompletedTask;
        };
        if (throws) { await Assert.ThrowsAsync<IOException>(() => f.Next()); }
        else { Assert.Equal(LaneResult.Unconfirmed, await f.Next()); }
        Assert.Contains(("direct", DeliveryNoticeCause.Unconfirmed), f.Causes);
    }

    [Fact]
    public async Task A_revocation_notice_can_reenter_after_the_item_is_removed()
    {
        using var f = new Fake(dispatch: true);
        var revoked = false;
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user"), "body", () => true, () => revoked);
        f.Noticing = () => { f.Noticing = null; Assert.True(f.Add("reentrant")); };
        revoked = true;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Single(f.Records, r => r.State == "dropped");
        Assert.True(f.Scheduler.HasPending("target"));
    }

    [Fact]
    public async Task Person_granted_agent_urgent_overtakes_queued_work_and_consumes_one_grant()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        var queued = Guid.NewGuid(); var urgent = Guid.NewGuid();
        f.Scheduler.Offer(queued, "target", new("agent"), "body", () => true);
        Assert.Equal(DeliveryOfferState.Pending, f.Urgent(urgent).State);
        Assert.Single(f.Records, r => r.State == "priority" && r.Reason == "consumed" && r.Header.Id == urgent.ToString());
        f.Screen = (false, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.False(f.LastRequireIdle);
        Assert.Equal(urgent.ToString(), Assert.Single(f.Sent).Id);
        Assert.Equal("u1", f.Sent[0].Seq);
        Assert.Contains(f.Records, r => r.State == "enqueued" && r.Header.Id == urgent.ToString() && r.Header.Priority == "urgent");
    }

    [Fact]
    public async Task Agent_urgent_without_a_capability_is_demoted_truthfully_and_waits_for_idle()
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var id = Guid.NewGuid(); var status = f.Urgent(id);
        Assert.Equal(DeliveryOfferState.Pending, status.State);
        Assert.Contains("no-capability", status.Reason);
        Assert.Contains("no-capability", f.Scheduler.Query(id, "target", new("agent")).Reason);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.Reason == "consumed");
        Assert.Contains(f.Records, r => r.State == "enqueued" && r.Header.Priority == "normal");
    }

    [Fact]
    public void Missing_reason_is_refused_naming_the_target_and_spends_nothing()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        var status = f.Urgent(Guid.NewGuid(), " ");
        Assert.Equal(DeliveryOfferState.Refused, status.State);
        Assert.Contains("target", status.Reason); Assert.Contains("missing-reason", status.Reason);
        Assert.DoesNotContain(f.Records, r => r.Reason is "granted" or "consumed");
    }

    [Fact]
    public void An_urgent_offer_after_ten_owner_messages_consumes_its_grant_once()
    {
        using var f = new Fake(dispatch: true); f.Grant(1);
        for (var i = 0; i < 10; i++) { f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true); }
        var id = Guid.NewGuid(); var status = f.Urgent(id);
        Assert.Equal(DeliveryOfferState.Pending, status.State);
        Assert.Equal(DeliveryOfferState.Pending, f.Urgent(id).State);
        Assert.Single(f.Records, r => r.Reason == "consumed");
        Assert.Contains("quota", f.Urgent(Guid.NewGuid()).Reason);
    }

    [Fact]
    public async Task Revoked_capability_demotes_the_pending_urgent_item_before_any_key_is_sent()
    {
        using var f = new Fake(dispatch: true); var cap = f.Grant();
        var id = Guid.NewGuid(); f.Urgent(id);
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow());
        f.Screen = (false, true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Contains(f.Records, r => r.State == "demoted" && r.Header.Id == id.ToString() && r.Header.Priority == "normal");
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.True(f.LastRequireIdle); Assert.Equal("q1", Assert.Single(f.Sent).Seq);
    }

    [Fact]
    public async Task Pending_offer_owns_no_reply_slot_and_dedupes_bound_sender_target_body()
    {
        using var f = new Fake(dispatch: true) { Screen = (false, true) };
        var id = Guid.NewGuid(); var sender = new DeliverySender("user", "Friendly");
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, "e\u00AD\u0301", () => f.Active).State);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Offer(id, "target", sender, "changed", () => true).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Query(id, "other", sender).State);
        Assert.Equal(DeliveryOfferState.Refused, f.Scheduler.Query(id, "target", new("other")).State);
        f.Screen = (true, true);
        await f.Next().WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(sender, f.LastSender); Assert.True(f.LastRequireIdle);
        Assert.Equal(1, Assert.Single(f.Sent).N);
        Assert.Equal("q1", f.Sent[0].Seq);
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", sender).State);
        f.Active = false;
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Offer(id, "target", sender, "e\u00AD\u0301", () => f.Active).State);
        await f.Next(); Assert.Single(f.Sent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Post_handoff_journal_failure_never_reports_delivery_or_admits_more_work(bool confirmed)
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(confirmed ? AnswerOutcome.Delivered : AnswerOutcome.Unconfirmed) };
        var id = Guid.NewGuid(); var sender = new DeliverySender("user");
        f.Scheduler.Offer(id, "target", sender, "body", () => true);
        f.Sending = () => { f.FailWrite = true; return Task.CompletedTask; };
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        Assert.Throws<InvalidOperationException>(() => f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "more", () => true));
    }

    [Fact]
    public async Task Owner_overtakes_a_pending_offer_before_ReplyService_gets_the_shared_slot()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var agent = Guid.NewGuid(); var owner = Guid.NewGuid();
        f.Scheduler.Offer(agent, "target", new("agent"), "body", () => true);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Scheduler.Offer(owner, "target", new("user", Owner: true), "owner", () => true);
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting);
        f.Screen = (false, true); await f.Next(); Assert.False(f.LastRequireIdle);
        f.Screen = (true, true); await f.Next();
        Assert.Equal(new[] { owner.ToString(), agent.ToString() }, f.Sent.Select(h => h.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_and_same_id_never_resubmit_handoff_or_promote_Typed_to_delivered(bool handoff)
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed) { Stage = ReplyStage.Typed } };
        var id = Guid.NewGuid(); var sender = new DeliverySender("user");
        f.Scheduler.Offer(id, "target", sender, "body", () => true);
        if (handoff) { await f.Next(); Assert.Equal(DeliveryOfferState.Unconfirmed, f.Scheduler.Query(id, "target", sender).State); }
        using var restarted = new Fake(f.Records, dispatch: true);
        Assert.Equal(handoff ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Dropped, restarted.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        await restarted.Next(); Assert.Empty(restarted.Sent);
    }

    [Fact]
    public async Task Revoked_authority_and_failed_handoff_flush_send_zero_keys()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid(); var sender = new DeliverySender("user");
        f.Scheduler.Offer(id, "target", sender, "body", () => f.Active);
        f.Active = false;
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", sender, "body", () => true).State);
        await f.Next(); Assert.Empty(f.Sent);
        f.Active = true; f.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
    }

    [Fact]
    public async Task Explicit_revocation_seen_in_the_final_fence_cannot_renew_and_a_new_offer_proceeds()
    {
        using var f = new Fake(dispatch: true);
        var old = Guid.NewGuid(); var next = Guid.NewGuid(); var sender = new DeliverySender("user");
        var revoked = false;
        f.Scheduler.Offer(old, "target", sender, "old", () => true, () => revoked);
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        revoked = true; f.Gate.DoneTyping();
        Assert.Equal(LaneResult.Waiting, await waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        revoked = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(DeliveryOfferState.Dropped, f.Scheduler.Offer(old, "target", sender, "old", () => true).State);
        Assert.Contains(f.Notices, notice => notice.Id == old.ToString() && notice.Reason.Contains("revoked authority"));
        f.Scheduler.Offer(next, "target", sender, "new", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(next.ToString(), Assert.Single(f.Sent).Id);
    }

    [Fact]
    public async Task A_failed_revocation_flush_preserves_pending_evidence_and_freezes_without_a_drop_notice()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid(); var sender = new DeliverySender("user"); var revoked = false;
        f.Scheduler.Offer(id, "target", sender, "body", () => true, () => revoked);
        revoked = true; f.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(id, "target", sender).State);
        Assert.Empty(f.Sent); Assert.Empty(f.Notices);
        Assert.DoesNotContain(f.Records, record => record.State == "dropped");
        f.FailWrite = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Throws<InvalidOperationException>(() => f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "new", () => true));
    }

    [Fact]
    public async Task Owner_is_first_in_same_second_burst_and_lanes_have_no_false_gap()
    {
        using var f = new Fake();
        f.Add("a"); f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        f.Add("b", priority: "urgent"); f.Clock.Advance(TimeSpan.FromMilliseconds(200));
        f.Add("owner", DeliveryClass.Owner);
        for (var i = 0; i < 3; i++) { Assert.Equal(LaneResult.HandedOff, await f.Next()); }
        Assert.Equal(new[] { "owner", "a", "b" }, f.Sent.Select(h => h.Id));
        Assert.Equal(new[] { "u1", "q1", "q2" }, f.Sent.Select(h => h.Seq));
        Assert.Equal(new[] { "urgent", "normal", "normal" }, f.Sent.Select(h => h.Priority));
        Assert.DoesNotContain(f.Notices, n => n.Reason.Contains("gap", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Fyi_backlog_keeps_every_message_but_never_delays_owner()
    {
        using var f = new Fake();
        for (var i = 0; i < 200; i++) { Assert.True(f.Add("f" + i, priority: "fyi")); }
        f.Add("owner", DeliveryClass.Owner);
        await f.Next(); await f.Next();
        Assert.Equal(new[] { "owner", "f0" }, f.Sent.Select(h => h.Id));
        Assert.DoesNotContain(f.Records, r => r.State == "dropped");
        Assert.Empty(f.Notices);
    }

    [Fact]
    public async Task Owner_overtakes_system_without_demotion_or_capacity_refusal()
    {
        using var f = new Fake();
        f.Add("s0", DeliveryClass.System); f.Add("s1", DeliveryClass.System);
        for (var i = 0; i < 8; i++) { f.Add("o" + i, DeliveryClass.Owner); }
        Assert.True(f.Add("system-full", DeliveryClass.System));
        Assert.True(f.Add("o8", DeliveryClass.Owner));
        Assert.Equal(DeliveryState.Enqueued, f.Journal.State("target", "s1"));
        Assert.True(f.Add("o9", DeliveryClass.Owner));
        Assert.True(f.Add("o10", DeliveryClass.Owner));
        Assert.Empty(f.Notices);
        for (var i = 0; i < 14; i++) { await f.Next(); }
        Assert.Equal(new[] { "o0", "o1", "o2", "o3", "o4", "o5", "o6", "o7", "o8", "o9", "o10", "s0", "s1", "system-full" },
            f.Sent.Select(h => h.Id));
    }

    [Fact]
    public async Task Normal_and_fyi_offers_after_fifty_items_keep_FIFO_and_dedupe()
    {
        using var f = new Fake();
        for (var i = 0; i < 50; i++) { Assert.True(f.Add("n" + i)); }
        Assert.True(f.Add("new"));
        Assert.True(f.Add("new-fyi", priority: "fyi"));
        Assert.True(f.Add("new"));
        Assert.Equal(52, f.Records.Count(r => r.State == "enqueued"));
        Assert.Empty(f.Notices);
        await f.Next(); Assert.Equal("n0", Assert.Single(f.Sent).Id);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData(false, true)]
    [InlineData(true, null)]
    [InlineData(true, false)]
    public async Task Queueable_waits_without_reservation_when_box_or_idle_is_unsafe(bool? idle, bool? empty)
    {
        using var f = new Fake { Screen = (idle, empty) };
        f.Add("a");
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.DoesNotContain(f.Records, r => r.State == "handoff");
    }

    [Fact]
    public async Task Flushed_handoff_survives_kill_before_keys_and_resumes_each_session_lane()
    {
        using var f = new Fake();
        f.Add("old"); f.Sending = () => throw new IOException("killed");
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Empty(f.Sent);
        Assert.Contains(f.Records, r => r.State == "handoff" && r.Header.Seq == "q1");
        using var restarted = new Fake(f.Records);
        restarted.Add("new"); restarted.Add("owner", DeliveryClass.Owner);
        restarted.Add("other", session: "other");
        await restarted.Next(); await restarted.Next(); await restarted.Next("other");
        Assert.Equal(new[] { "u1", "q2", "q1" }, restarted.Sent.Select(h => h.Seq));
    }

    [Fact]
    public async Task Shared_delivery_gate_serializes_and_owner_overtakes_waiting_queue()
    {
        using var f = new Fake();
        f.Add("a");
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Add("owner", DeliveryClass.Owner);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        f.Gate.DoneTyping();
        Assert.Equal(LaneResult.HandedOff, await waiting);
        Assert.Equal("owner", Assert.Single(f.Sent).Id);
    }

    [Fact]
    public async Task Failed_handoff_flush_sends_no_keys()
    {
        using var f = new Fake();
        f.Add("a"); f.FailWrite = true;
        await Assert.ThrowsAsync<IOException>(() => f.Next());
        Assert.Empty(f.Sent);
    }

    [Fact]
    public async Task Owner_enters_backlogged_lanes_without_dropping_displaced_system()
    {
        using var f = new Fake();
        for (var i = 0; i < 50; i++) { f.Add("n" + i); }
        for (var i = 0; i < 10; i++) { f.Add("s" + i, DeliveryClass.System); }
        Assert.True(f.Add("owner", DeliveryClass.Owner));
        Assert.DoesNotContain(f.Records, r => r.State is "dropped" or "demoted");
        Assert.Empty(f.Notices);
        f.Screen = (false, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal("owner", Assert.Single(f.Sent).Id);
        f.Screen = (true, true);
        for (var i = 0; i < 11; i++) { await f.Next(); }
        Assert.Equal("n0", f.Sent[^1].Id);
        Assert.Contains(f.Sent, h => h.Id == "s9");
    }

    [Fact]
    public async Task Urgent_waits_for_unknown_idle_or_occupied_box_and_post_key_failure_never_retries()
    {
        using var f = new Fake();
        f.Add("owner", DeliveryClass.Owner);
        f.Screen = (null, true); Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Screen = (true, false); Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        f.Screen = (true, true); f.Sending = () => { f.FailWrite = true; return Task.CompletedTask; };
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Single(f.Sent);
        Assert.Contains(f.Notices, n => n.Reason.Contains("unconfirmed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Failed_priority_append_latches_the_scheduler_and_gate_even_after_storage_recovers()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true);
        f.FailWrite = true;
        Assert.Throws<IOException>(() => f.Urgent(Guid.NewGuid()));
        f.FailWrite = false;
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Sent);
        Assert.Null(f.Gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    [Fact]
    public async Task Failed_expiry_append_in_the_final_fence_latches_the_gate_and_refuses_lifecycle_exclusion()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        f.Urgent(Guid.NewGuid());
        await f.Gate.WaitToTypeAsync();
        var waiting = f.Next();
        f.Clock.Advance(TimeSpan.FromHours(3)); f.FailWrite = true;
        f.Gate.DoneTyping();
        await Assert.ThrowsAsync<IOException>(() => waiting);
        f.FailWrite = false;
        Assert.Empty(f.Sent);
        Assert.Null(f.Gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    [Fact]
    public async Task Backwards_clock_refusal_is_not_journal_uncertainty()
    {
        using var f = new Fake(dispatch: true); var cap = f.Grant();
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow().AddMinutes(1));
        Assert.Throws<InvalidOperationException>(() => f.Urgent(Guid.NewGuid()));
        f.Screen = (true, true);
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        using var exclusion = f.Gate.TryExclude(TimeSpan.FromSeconds(5), out _);
        Assert.NotNull(exclusion);
    }

    [Fact]
    public void Owner_backlog_does_not_demote_a_granted_agent_or_system_item()
    {
        using var f = new Fake(dispatch: true); f.Grant();
        for (var i = 0; i < 8; i++) { f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true); }
        var agent = Guid.NewGuid(); f.Urgent(agent);
        Assert.True(f.Add("sys", DeliveryClass.System));
        f.Scheduler.Offer(Guid.NewGuid(), "target", new("user", Owner: true), "owner", () => true);
        Assert.DoesNotContain(f.Records, r => r.State == "demoted");
    }

    [Fact]
    public async Task Lapsed_urgent_stays_queued_after_fifty_items_without_evicting_fyi()
    {
        using var f = new Fake(dispatch: true); var cap = f.Grant();
        f.Add("fyi", priority: "fyi");
        for (var i = 0; i < 49; i++) { f.Add("n" + i); }
        var id = Guid.NewGuid(); f.Urgent(id);
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow());
        f.Screen = (false, true);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.DoesNotContain(f.Records, r => r.State == "dropped" && r.Header.Id == id.ToString());
        Assert.DoesNotContain(f.Records, r => r.State == "dropped");
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(id, "target", new("agent")).State);
    }

    [Fact]
    public async Task Query_keeps_a_runtime_demotion_after_handoff_and_beside_a_transport_reason()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        var cap = f.Grant(); var id = Guid.NewGuid(); f.Urgent(id);
        f.Journal.RevokePriority(cap.Id, Person, Receiver, () => true, f.Clock.GetUtcNow());
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        var status = f.Scheduler.Query(id, "target", new("agent"));
        Assert.Equal(DeliveryOfferState.Unconfirmed, status.State);
        Assert.Contains("priority no longer current", status.Reason);
        Assert.Contains("typed unknown", status.Reason);
    }

    [Fact]
    public async Task Query_keeps_an_admission_demotion_beside_a_transport_reason()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        var id = Guid.NewGuid(); f.Urgent(id);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        var status = f.Scheduler.Query(id, "target", new("agent"));
        Assert.Contains("no-capability", status.Reason);
        Assert.Contains("typed unknown", status.Reason);
    }
}