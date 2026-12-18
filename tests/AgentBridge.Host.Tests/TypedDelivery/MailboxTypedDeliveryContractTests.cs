using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// outcome_guard (#4791) for #6191: typing behind a doorbell holds on unknown evidence (no key, no 120 s timeout); a replacement retires the ring keyless.
// And for mailbox-default PR2: an unproven reader's agent mail is held behind its probe, then typed once two minutes pass with no read; owner words never wait.
public sealed partial class MailboxActivationTests
{
    [Fact]
    public async Task An_unproven_readers_agent_mail_is_typed_two_minutes_after_its_probe_and_owner_words_are_typed_at_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        typed.Complete = true;
        DeliveryQueueItem Item(DeliverySender from, string words) => new(Guid.NewGuid(), S, S, from, words, "account", source.Process!, time.GetUtcNow());
        var agent = Item(new("peer"), "agent words");
        lane.Offer(agent.Request, S, agent.Sender, agent.Body, () => true, durable: agent); await pump.WhenIdleAsync();
        Assert.Equal<(string?, bool)>([(Doorbell.Probe(S), false), ("", true)], console.Sent.Select(s => ((string?)s.Text, s.Enter)));
        Assert.Empty(typed.Sent);
        var owner = Item(new("me", Owner: true), "owner words");
        lane.Offer(owner.Request, S, owner.Sender, owner.Body, () => true, durable: owner); await pump.WhenIdleAsync();
        DeliveryOfferState? State(DeliveryQueueItem item) => lane.Status(item.Request, S, item.Sender)?.State;
        Assert.Equal((DeliveryOfferState.Delivered, true), (State(owner), State(agent) != DeliveryOfferState.Delivered)); // owner words go at once
        time.Advance(TimeSpan.FromSeconds(119)); source.Change(); await pump.WhenIdleAsync();
        Assert.NotEqual(DeliveryOfferState.Delivered, State(agent)); Assert.Single(typed.Sent);
        time.Advance(TimeSpan.FromSeconds(1)); source.Change(); await pump.WhenIdleAsync();
        Assert.Equal((DeliveryOfferState.Delivered, DeliveryOfferState.Delivered), (State(owner), State(agent)));
        Assert.Equal(2, typed.Sent.Count); Assert.Equal(2, console.Sent.Count); // typed as before; the probe was the only keys of its own
        Assert.Empty(journal!.Mailbox(S));
    }

    [Theory, InlineData(false, false), InlineData(false, true), InlineData(true, false), InlineData(true, true)]
    public async Task Journal_doubt_takes_precedence_over_a_missing_mailbox_or_an_older_doorbell_blocker(bool damaged, bool mailbox)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var records = new List<DeliveryJournalRecord>();
        using (var seed = new DeliveryJournal(new byte[32],
            bytes => records.Add(JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!), _ => { }, time: time))
        { seed.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, default)); }
        if (damaged) { records.Add(records[0] with { Hmac = "" }); }
        var (lane, pump) = Open(reader: true, mailbox: mailbox, replay: records); using var owned = lane; await using var pumping = pump;
        if (!damaged)
        {
            failing = true;
            Assert.Throws<System.IO.IOException>(() => journal!.CloseRing(S, Assert.Single(journal.Rings(S)), "ring-retired", "lane-clear"));
            failing = false;
        }
        Assert.Equal(damaged, journal!.RingsDamaged);
        Assert.Equal(!damaged, journal.Uncertain);
        var deferral = lane.ReadDeferral(S);
        Assert.Equal(damaged ? "journal-damaged" : "journal-uncertain", deferral?.Blocker);
        Assert.Equal("doorbell-parked", deferral?.Reason);
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    [Theory]
    [InlineData("transcript-unknown"), InlineData("composer-unknown"), InlineData("composer-not-empty")]
    [InlineData("idle-unknown"), InlineData("not-idle"), InlineData("binding-unknown"), InlineData("clear-window")]
    public async Task A_parked_doorbell_names_its_exact_blocker_without_releasing_typed_work(string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        var ring = Assert.Single(journal!.Rings(S));
        mode = MessageDeliverySettings.Off;
        source.Activity = new() { UserMessage = expected == "transcript-unknown" ? null : "a person's words", TurnCount = 1 };
        laneBox = expected switch
        {
            "composer-unknown" => (true, null), "composer-not-empty" => (true, false),
            "idle-unknown" => (null, true), "not-idle" => (false, true), _ => (true, true)
        };
        if (expected == "binding-unknown") { source.Process = new(42, null); }
        await Send(lane, pump, "typed words", new(42, Started));
        time.Advance(TimeSpan.FromSeconds(11));
        source.Change(); await pump.WhenIdleAsync();
        var deferral = lane.ReadDeferral(S);
        Assert.Equal("doorbell-parked", deferral?.Reason);
        Assert.Equal("composer-unverified", deferral?.LaneError);
        var diagnostic = JsonSerializer.SerializeToElement(deferral, ProtocolJson.Options);
        Assert.True(diagnostic.TryGetProperty("blocker", out var blocker));
        Assert.Equal(expected, blocker.GetString());
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
        Assert.Equal(ring.Id, Assert.Single(journal.Rings(S)).Id);
        Assert.Empty(typed.Sent); Assert.Equal(2, console.Sent.Count);
    }

    // Chief S54 (an idle lead 38 minutes behind "doorbell parked"): an unreadable box or a lost binding holds a ring no longer than the
    // park bound. The pump wakes itself at the bound with no other event, and the ring retires keyless.
    [Theory, InlineData("composer-unknown"), InlineData("binding-unknown")]
    public async Task A_doorbell_parked_on_an_unknown_box_or_binding_retires_at_the_park_bound_on_the_pumps_own_wake(string blocker)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var rungAt = time.GetUtcNow();
        await Send(lane, pump, "private words");
        mode = MessageDeliverySettings.Off;
        source.Activity = new() { UserMessage = "a person's words", TurnCount = 1 };
        laneBox = blocker == "composer-unknown" ? (true, null) : (true, true);
        if (blocker == "binding-unknown") { source.Process = new(42, null); }
        await Send(lane, pump, "typed words", new(42, Started));
        time.Advance(TimeSpan.FromSeconds(11));
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal((blocker, true), (lane.ReadDeferral(S)?.Blocker, Assert.Single(journal!.Rings(S)).Pending));
        time.Advance(rungAt + DoorbellRinger.ParkBound - TimeSpan.FromSeconds(1) - time.GetUtcNow()); // the pump arms no closer than 250 ms
        await pump.WhenIdleAsync();
        Assert.True(Assert.Single(journal.Rings(S)).Pending);
        time.Advance(TimeSpan.FromSeconds(1));
        await pump.WhenIdleAsync();
        Assert.Equal(("ring-retired", "lane-clear"), (journal.Rings(S)[0].State, journal.Rings(S)[0].Reason));
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.NotEqual("doorbell-parked", lane.ReadDeferral(S)?.Reason);
        // Retiring pressed no key and no fresh ring typed into an unknown box or binding; the held typed work is released to its own lane's
        // guards, which still refuse an unreadable box.
        Assert.Equal((blocker == "binding-unknown" ? 1 : 0, 2), (typed.Sent.Count, console.Sent.Count));
    }
    [Fact]
    public async Task A_doorbell_blocker_refreshes_without_restarting_its_park_or_replaying_keys()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        mode = MessageDeliverySettings.Off;
        source.Activity = new() { TurnCount = 1 };
        await Send(lane, pump, "typed words");
        time.Advance(TimeSpan.FromSeconds(121));
        source.Change(); await pump.WhenIdleAsync();
        var before = lane.ReadDeferral(S)!;
        Assert.Equal("transcript-unknown", before.Blocker);
        Assert.True(Assert.Single(journal!.Rings(S)).Pending);
        Assert.Empty(typed.Sent); Assert.Equal(2, console.Sent.Count);
        ProcessAncestry caller = new([new PeerProcess(42, Started, "node.exe")], true);
        var page = opened!.Read(S, caller); Assert.Null(page.Refused);
        Assert.Null(opened.Commit(S, caller, page.Page!).Refused);
        source.Activity = new() { UserMessage = "a person's words", TurnCount = 1 };
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("clear-window", lane.ReadDeferral(S)?.Blocker);
        Assert.Equal(before.Since, lane.ReadDeferral(S)?.Since);
        typed.Complete = true;
        time.Advance(TimeSpan.FromSeconds(120));
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("ring-retired", Assert.Single(journal.Rings(S)).State);
        Assert.Equal([S], typed.Sent); Assert.Equal(2, console.Sent.Count);
        Assert.Null(lane.ReadDeferral(S));
    }

    [Theory, InlineData("no-message"), InlineData("replaced")]
    public async Task Typed_delivery_behind_a_doorbell_holds_on_unknown_evidence_and_goes_once_the_ring_retires(string then)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the queue store keeps items under DPAPI
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal((0, 2), (typed.Sent.Count, console.Sent.Count)); // mailed: one doorbell and its Enter
        mode = MessageDeliverySettings.Off;
        if (then == "replaced") { source.Process = new(43, Started.AddMinutes(1)); source.Change(); }
        source.Activity = new() { UserMessage = then == "replaced" ? "a person's words" : null, TurnCount = 1 };
        await Send(lane, pump, "typed words");
        if (then == "no-message")
        {
            Assert.Empty(typed.Sent);
            time.Advance(TimeSpan.FromSeconds(121)); await Send(lane, pump, "more typed words");
            Assert.Equal("doorbell-parked", lane.ReadDeferral(S)?.Reason);
        }
        Assert.Equal(then == "replaced" ? [S] : [], typed.Sent);
        Assert.Equal(2, console.Sent.Count);
    }
}
