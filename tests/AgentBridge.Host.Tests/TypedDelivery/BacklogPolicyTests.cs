using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// #6158: typed-route backlog policy (TTL, topic supersede, per-sender summary).
public sealed partial class DeliveryLaneSchedulerTests
{
    static readonly DeliverySender Quality = new("m/quality", "Quality"), Sre = new("m/sre", "SRE");

    [Fact]
    public async Task TypedDelivery_A_queued_fyi_notice_expires_at_its_ttl_even_while_the_target_is_busy_and_owner_and_system_words_never_do()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", Quality, "body", () => true, priority: new("fyi"));
        f.Add("owner-1", DeliveryClass.Owner); f.Add("system-1", DeliveryClass.System, "fyi");
        f.Screen = (false, false);
        f.Clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        await f.Next();
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(id, "target", Quality).State);
        f.Clock.Advance(TimeSpan.FromHours(24));
        await f.Next();
        var status = f.Scheduler.Query(id, "target", Quality);
        Assert.Equal((DeliveryOfferState.Dropped, "ttl"), (status.State, status.Reason));
        Assert.Equal((id.ToString("D"), DeliveryNoticeCause.Expired), Assert.Single(f.Causes));
        Assert.NotEqual(DeliveryState.Dropped, f.Journal.State("target", "owner-1"));
        Assert.NotEqual(DeliveryState.Dropped, f.Journal.State("target", "system-1"));
    }

    // #6415: reliable accepted work never silently expires; only an explicit fyi notice does.
    [Fact]
    public async Task TypedDelivery_A_queued_normal_agent_item_never_expires_however_long_the_target_stays_busy()
    {
        using var f = new Fake(dispatch: true);
        var normal = Guid.NewGuid();
        var unmarked = Guid.NewGuid();
        f.Scheduler.Offer(normal, "target", Quality, "normal", () => true, priority: new("normal"), verifiedPrincipal: Peer);
        f.Scheduler.Offer(unmarked, "target", Sre, "unmarked", () => true);
        f.Screen = (false, false);
        foreach (var hours in new[] { 4, 24, 24 * 7 })
        {
            f.Clock.Advance(TimeSpan.FromHours(hours));
            await f.Next();
        }
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(normal, "target", Quality).State);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(unmarked, "target", Sre).State);
        Assert.Empty(f.Causes);
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
    }

    [Fact]
    public async Task TypedDelivery_A_190_item_backlog_types_the_live_items_with_one_expired_count_per_sender_never_190_turns()
    {
        using var f = new Fake(dispatch: true, batch: true)
        { DispatchResult = new(AnswerOutcome.Unconfirmed, "refused before keys") { KeyDisposition = ReplyKeyDisposition.NoKeysSent } };
        for (var i = 0; i < 190; i++)
        { f.Scheduler.Offer(Guid.NewGuid(), "target", i % 3 == 0 ? Sre : Quality, "old " + i, () => true, priority: new("fyi"), verifiedPrincipal: Peer); }
        f.Clock.Advance(TimeSpan.FromHours(4));
        f.Scheduler.Offer(Guid.NewGuid(), "target", Quality, "live 1", () => true, verifiedPrincipal: Peer);
        f.Scheduler.Offer(Guid.NewGuid(), "target", Quality, "live 2", () => true, verifiedPrincipal: Peer);
        f.Scheduler.Offer(Guid.NewGuid(), "target", Sre, "live 3", () => true, verifiedPrincipal: Peer with { Session = "sess-10" });
        // #7798: no key went, so the batch is offered again under fresh ids, behind the live item still queued.
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal((1, "live 1  live 2"), (f.Dispatches, f.LastFrame));
        Assert.Equal("q=1 Quality 0 expired 126, SRE 1 expired 64", f.LastSummary);
        Assert.Equal(190, f.Causes.Count(c => c.Cause == DeliveryNoticeCause.Expired));
        // The summary rides the host's provenance line, never the sender's text; a bracket cannot close it early.
        Assert.EndsWith(" · q=1 SRE 1 · not typed by your user] live", LiteDeliver.Frame(Peer, "r", "live", summary: "q=1 SRE 1]"), StringComparison.Ordinal);
        // No key went, so the counts are still owed; once keys go they retire.
        f.DispatchResult = new(AnswerOutcome.Delivered);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(("live 3", "q=2 Quality 2 expired 126, SRE 0 expired 64"), (f.LastFrame, f.LastSummary));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(("live 1  live 2", null), (f.LastFrame, f.LastSummary));
        f.Scheduler.Offer(Guid.NewGuid(), "target", Quality, "live 4", () => true, verifiedPrincipal: Peer);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(("live 4", null), (f.LastFrame, f.LastSummary));
    }

    [Fact]
    public async Task TypedDelivery_A_parked_lane_still_expires_its_queued_fyi_notices_and_keeps_its_reliable_items()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        f.Scheduler.Offer(Guid.NewGuid(), "target", Quality, "typed", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        var queued = Guid.NewGuid();
        var reliable = Guid.NewGuid();
        f.Scheduler.Offer(queued, "target", Quality, "queued", () => true, priority: new("fyi"));
        f.Scheduler.Offer(reliable, "target", Quality, "reliable", () => true);
        f.Screen = (false, false);
        f.Clock.Advance(TimeSpan.FromHours(4));
        await f.Next();
        Assert.True(f.Scheduler.CanResume("target"));
        Assert.Equal(DeliveryOfferState.Dropped, f.Scheduler.Query(queued, "target", Quality).State);
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(reliable, "target", Quality).State);
    }

    [Fact]
    public async Task TypedDelivery_A_newer_offer_on_the_same_sender_and_topic_replaces_the_unsent_one_in_its_queue_place()
    {
        using var f = new Fake(dispatch: true, batch: true);
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        f.Scheduler.Offer(ids[0], "target", Quality, "ci v1", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        f.Scheduler.Offer(ids[1], "target", Quality, "other", () => true, verifiedPrincipal: Peer);
        f.Scheduler.Offer(ids[2], "target", Sre, "sre ci", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        f.Scheduler.Offer(ids[3], "target", Quality, "ci v2", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        var old = f.Scheduler.Query(ids[0], "target", Quality);
        Assert.Equal((DeliveryOfferState.Dropped, "superseded"), (old.State, old.Reason));
        Assert.Equal((ids[0].ToString("D"), DeliveryNoticeCause.Superseded), Assert.Single(f.Causes));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal("ci v2  other  sre ci", f.LastFrame);
        Assert.Equal("q=0 Quality 0 replaced 1", f.LastSummary);
        Assert.Throws<ArgumentException>(() => DeliveryPriorityRequest.Validate("normal", null, "bad topic!"));
    }

    [Fact]
    public async Task TypedDelivery_Offers_during_a_dispatch_still_supersede_queued_items_but_never_the_in_flight_one()
    {
        using var f = new Fake(dispatch: true, batch: true);
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        f.Scheduler.Offer(ids[0], "target", Quality, "ci v1", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        f.BeforeLimit = () =>
        {
            f.BeforeLimit = null;
            f.Scheduler.Offer(ids[1], "target", Quality, "ci v2", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
            f.Scheduler.Offer(ids[2], "target", Quality, "ci v3", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        };
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(("ci v1", "q=1 Quality 1 replaced 1"), (f.LastFrame, f.LastSummary));
        Assert.Equal((DeliveryOfferState.Dropped, "superseded"), (f.Scheduler.Query(ids[1], "target", Quality).State, f.Scheduler.Query(ids[1], "target", Quality).Reason));
        Assert.Equal((ids[1].ToString("D"), DeliveryNoticeCause.Superseded), Assert.Single(f.Causes));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(("ci v3", null), (f.LastFrame, f.LastSummary));
    }

    [Fact]
    public async Task TypedDelivery_A_summary_too_long_for_every_sender_keeps_whole_parts_and_owes_the_rest_to_the_next_handoff()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var senders = "ABCD".Select(c => new DeliverySender("m/" + c, new string(c, 24))).ToArray();
        foreach (var sender in senders)
        {
            f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "v1", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
            f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "v2", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        }
        string Part(char c) => new string(c, 24) + " 0 replaced 1";
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal($"q=0 {Part('A')}, {Part('B')}", f.LastSummary);
        f.Scheduler.Offer(Guid.NewGuid(), "target", Quality, "live", () => true, verifiedPrincipal: Peer);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal($"q=0 {Part('C')}, {Part('D')}", f.LastSummary);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TypedDelivery_A_member_trimmed_from_the_batch_is_still_replaced_by_a_newer_offer_on_its_topic(bool third)
    {
        using var f = new Fake(dispatch: true, batch: true) { ComposerFit = t => !t.Contains("ci v1", StringComparison.Ordinal) };
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        f.Scheduler.Offer(ids[0], "target", Quality, "head", () => true, verifiedPrincipal: Peer);
        void Ci(int v) => f.Scheduler.Offer(ids[v], "target", Quality, $"ci v{v}", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        Ci(1);
        f.BeforeLimit = () => { f.BeforeLimit = null; Ci(2); };
        if (third) { f.Sending = () => { f.Sending = () => Task.CompletedTask; Ci(3); return Task.CompletedTask; }; }
        Assert.Equal((LaneResult.HandedOff, "head"), (await f.Next(), f.LastFrame));
        var old = f.Scheduler.Query(ids[1], "target", Quality);
        Assert.Equal((DeliveryOfferState.Dropped, "superseded"), (old.State, old.Reason));
        Assert.Equal(ids[1..(third ? 3 : 2)].Select(id => (id.ToString("D"), DeliveryNoticeCause.Superseded)), f.Causes);
        f.ComposerFit = null;
        Assert.Equal((LaneResult.HandedOff, third ? "ci v3" : "ci v2"), (await f.Next(), f.LastFrame));
    }

    [Fact]
    public async Task TypedDelivery_Senders_sharing_a_label_keep_their_own_counts()
    {
        using var f = new Fake(dispatch: true, batch: true);
        DeliverySender[] senders = [new("m/x", "build"), new("m/y", "build")];
        foreach (var sender in senders)
        {
            f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "v1", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
            f.Scheduler.Offer(Guid.NewGuid(), "target", sender, "v2", () => true, priority: new("normal", Topic: "ci"), verifiedPrincipal: Peer);
        }
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        var parts = System.Text.RegularExpressions.Regex.Match(f.LastSummary ?? "", @"^q=0 build-([0-9a-f]{4}) 0 replaced 1, build-([0-9a-f]{4}) 0 replaced 1$");
        Assert.True(parts.Success && parts.Groups[1].Value != parts.Groups[2].Value, f.LastSummary);
    }

    [Fact]
    public async Task TypedDelivery_A_claude_lane_never_refuses_its_head_as_too_large_from_the_advisory_fit()
    {
        using var f = new Fake(dispatch: true) { Adapter = AgentKind.Claude, ComposerFit = _ => false };
        var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", Quality, "head", () => true, verifiedPrincipal: Peer);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(id, "target", Quality).State);
    }
}
