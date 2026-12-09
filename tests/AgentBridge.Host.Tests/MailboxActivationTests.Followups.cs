using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxActivationTests
{
    [Theory, InlineData("off"), InlineData("all"), InlineData("fleet")]
    public async Task Unavailable_launch_provenance_neither_breaks_typed_delivery_nor_stops_the_pump(string setting)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        mode = setting; laneBox = (false, false); typed.Complete = true;
        var probes = 0; fleetProof = _ => { probes++; throw new InvalidOperationException("unfinished launch"); };
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal(setting == "all" ? 1 : 0, journal!.Mailbox(S).Length);
        Assert.Equal(setting == "fleet", probes > 0);
        laneBox = (true, true); source.Change(); await pump.WhenIdleAsync();
        Assert.Equal(setting == "all" ? [] : [S], typed.Sent);
        Assert.DoesNotContain(logs, l => l.Contains("stopped for this host run", StringComparison.Ordinal));
        if (setting == "fleet") { Assert.Contains(logs, l => l.Contains("provenance unavailable", StringComparison.Ordinal)); }
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Fleet_mode_files_only_a_proven_reader_with_fleet_launch_provenance(bool launched)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        (mode, fleet) = (MessageDeliverySettings.Fleet, launched);
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal(launched ? 1 : 0, journal!.Mailbox(S).Length);
        Assert.Equal(launched ? [] : [S], typed.Sent);
        Assert.Equal(launched ? 2 : 0, console.Sent.Count);
    }

    // ticks: the clock moves while the expiry persists, so a fresh TTL-batch resample would miss the refusal (thread r4850947621).
    [Theory, InlineData(false), InlineData(true)]
    public async Task An_existing_mailbox_TTL_batch_defers_migration_without_typed_expiry(bool ticks)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false); ttl = 240;
        onLog = l => { if (ticks && l.StartsWith("mailbox expiry:", StringComparison.Ordinal)) { ticks = false; time.Advance(TimeSpan.FromMilliseconds(1)); } };
        var (lane, pump) = Open(reader: false, held: true); using var owned = lane; await using var pumping = pump;
        time.Advance(TimeSpan.FromSeconds(30)); // the mail falls due between sweep minutes
        var store = new MailboxStore(folder, journal!, new DeliveryQueueStore(folder), logs.Add, time);
        var mail = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "older mail", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(MailboxAdmission.Queued, store.Accept(mail, "agent", "normal"));
        await Send(lane, pump, "typed backlog");
        // The fake clock runs the minute sweep at the end of an advance; the last step crosses no sweep, so the migration expires the mail.
        time.Advance(TimeSpan.FromHours(4) - TimeSpan.FromSeconds(1)); time.Advance(TimeSpan.FromSeconds(2)); adverts.Read(First);
        Assert.DoesNotContain(logs, l => l.StartsWith("mailbox expiry:", StringComparison.Ordinal));
        pump.Start(); await pump.WhenIdleAsync();
        Assert.Single(journal!.PendingRecords(S));
        Assert.Equal("ttl", Assert.Single(journal.Mailbox(S)).Reason);
        time.Advance(TimeSpan.FromMilliseconds(1)); source.Change(); await pump.WhenIdleAsync();
        Assert.Empty(journal.PendingRecords(S));
        Assert.Equal(2, journal.Mailbox(S).Length);
        Assert.All(journal.Mailbox(S), e => Assert.Equal("ttl", e.Reason));
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    [Fact]
    public async Task Reader_proof_moves_a_mixed_typed_backlog_in_one_batch_before_one_doorbell()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false);
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        var items = new[] { new DeliverySender("peer"), new DeliverySender("host"), new DeliverySender("me", Owner: true) }
            .Select((sender, i) => new DeliveryQueueItem(Guid.NewGuid(), S, S, sender, $"private words {i}", "account", source.Process!, time.GetUtcNow())).ToArray();
        foreach (var item in items)
        {
            Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => true, durable: item).State);
        }
        await pump.WhenIdleAsync();
        Assert.Equal(3, journal!.PendingRecords(S).Length);
        adverts.Read(First); source.Change(); await pump.WhenIdleAsync();
        Assert.Empty(journal.PendingRecords(S));
        Assert.Equal([items[2].Request, items[0].Request, items[1].Request], journal.Mailbox(S).Select(e => e.Id));
        Assert.Equal(["owner", "agent", "agent"], journal.Mailbox(S).Select(e => e.Class));
        Assert.Single(journal.Mailbox(S).Select(e => e.Accepted.Mailbox!.Batch).Distinct());
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
        laneBox = (true, true); source.Change(); await pump.WhenIdleAsync();
        Assert.Equal(Doorbell.Format(new(0, 3, 1, 3, S)), console.Sent[0].Text);
        Assert.Equal(2, console.Sent.Count);
        foreach (var item in items)
        {
            Assert.Equal(DeliveryOfferState.Queued, lane.Status(item.Request, S, item.Sender)!.State);
            Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => true, durable: item).State);
        }
        Assert.Single(journal.Rings(S)); Assert.Empty(typed.Sent);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Migration_preserves_live_revocation_and_expires_overdue_agents_in_its_batch(bool overdue)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false); ttl = 1;
        var (lane, pump) = Open(reader: false, held: true); using var owned = lane; await using var pumping = pump;
        var revoked = false;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => true, () => revoked, durable: item).State);
        if (overdue) { time.Advance(TimeSpan.FromMinutes(2)); }
        adverts.Read(First); pump.Start(); await pump.WhenIdleAsync();
        var mail = Assert.Single(journal!.Mailbox(S));
        Assert.Equal(overdue ? "dropped" : "mailboxed", mail.State);
        Assert.Equal(overdue ? "ttl" : null, mail.Reason);
        Assert.Equal(item.At, mail.Accepted.RecordedAt);
        revoked = true; laneBox = (true, true); time.Advance(TimeSpan.FromMilliseconds(1));
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("dropped", Assert.Single(journal.Mailbox(S)).State);
        Assert.Equal(overdue ? "ttl" : "revoked", Assert.Single(journal.Mailbox(S)).Reason);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    // Thread r4852442031: a read checks the migrated offer's own fences, not a reconstructed authority, while the composer stays busy.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_migrated_message_is_held_from_reads_once_its_offer_is_revoked_or_no_longer_current(bool revoke)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false);
        var (lane, pump) = Open(reader: false, held: true); using var owned = lane; await using var pumping = pump;
        var (current, revoked) = (true, false);
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => current, () => revoked, durable: item).State);
        adverts.Read(First); pump.Start(); await pump.WhenIdleAsync();
        Assert.Equal("mailboxed", Assert.Single(journal!.Mailbox(S)).State);
        if (revoke) { revoked = true; } else { current = false; }
        var page = opened!.Read(S, new([new PeerProcess(42, Started, "node.exe")], true));
        Assert.DoesNotContain("private words", page.Text ?? "");
        Assert.Contains(logs, l => l.Contains($"inbox message held: session={S}", StringComparison.Ordinal));
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    // #6192: a committed page keeps its messages' offer fences, so a later delivery pass never lets a replay serve a revoked body.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_committed_page_of_migrated_mail_is_held_from_replay_once_its_offer_is_revoked_or_no_longer_current(bool revoke)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false);
        var (lane, pump) = Open(reader: false, held: true); using var owned = lane; await using var pumping = pump;
        var (current, revoked) = (true, false);
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => current, () => revoked, durable: item).State);
        adverts.Read(First); pump.Start(); await pump.WhenIdleAsync();
        ProcessAncestry caller = new([new PeerProcess(42, Started, "node.exe")], true);
        var page = opened!.Read(S, caller);
        Assert.Contains("private words", page.Text ?? "");
        Assert.Null(opened.Commit(S, caller, page.Page!).Refused);
        Assert.Equal("read", Assert.Single(journal!.Mailbox(S)).State);
        Assert.Contains("private words", opened.Replay(S, caller, page.Page!).Text ?? "");
        if (revoke) { revoked = true; } else { current = false; }
        laneBox = (true, true); // idle and empty, so the next message's ring judges the session's authority
        var next = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "later words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(next.Request, S, next.Sender, next.Body, () => true, () => false, durable: next).State);
        source.Change(); await pump.WhenIdleAsync();
        Assert.Contains(journal.Mailbox(S), e => e.Id == next.Request && e.State == "mailboxed");
        Assert.NotEmpty(console.Sent); // the ring ran, so Authorized judged the session
        Assert.DoesNotContain("private words", opened.Replay(S, caller, page.Page!).Text ?? "");
        Assert.DoesNotContain("private words", opened.Replay(S, caller, "last").Text ?? "");
    }

    [Theory]
    [InlineData("off"), InlineData("not-fleet"), InlineData("unproven"), InlineData("old-process"), InlineData("revoked"), InlineData("stop")]
    public async Task Migration_keeps_typed_work_when_its_setting_reader_incarnation_authority_or_dispatch_gate_is_not_current(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, true);
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        var current = true;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => current, durable: item).State);
        await pump.WhenIdleAsync();
        if (why != "unproven") { adverts.Read(First); }
        if (why == "off") { mode = MessageDeliverySettings.Off; }
        if (why == "not-fleet") { mode = MessageDeliverySettings.Fleet; }
        if (why == "revoked") { current = false; }
        if (why == "old-process") { source.Process = new(43, Started.AddSeconds(1)); adverts.Read(new(S, 43, Started.AddSeconds(1).UtcTicks)); }
        using var stop = why == "stop" ? await gate.PrepareStopAsync(TimeSpan.FromSeconds(1)) : null;
        if (why == "stop") { Assert.NotNull(stop); }
        source.Change(); await pump.WhenIdleAsync();
        Assert.Empty(journal!.Mailbox(S));
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_late_sighting_settles_only_its_retired_ring_even_without_pending_delivery(bool replacement)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false);
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        var old = journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
        journal.CloseRing(S, old, "ring-retired", "lane-clear");
        if (replacement) { journal.Ring(S, new(Guid.NewGuid().ToString("D"), 1, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow())); }
        source.Activity = new() { UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)), TurnCount = 1 };
        source.Change(); await pump.WhenIdleAsync();
        var rings = journal.Rings(S);
        Assert.Equal("ring-settled", rings[0].State);
        if (replacement) { Assert.True(rings[1].Pending); }
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal(replacement ? 2 : 1, journal.Rings(S).Length);
        laneBox = (true, true); source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    [Theory, InlineData("old"), InlineData("unreadable"), InlineData("position"), InlineData("process"), InlineData("not-typed")]
    public async Task A_retired_ring_requires_a_fresh_bound_consumed_sighting_inside_24_hours(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var ring = journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
        journal.CloseRing(S, ring, "ring-retired", why == "not-typed" ? "not-typed" : "lane-clear");
        if (why == "old") { time.Advance(TimeSpan.FromHours(24)); }
        if (why == "unreadable") { source.Transcript = false; }
        if (why == "process") { source.Process = new(43, Started.AddSeconds(1)); }
        source.Activity = new() { UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)), TurnCount = why == "position" ? 0 : 1 };
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("ring-retired", Assert.Single(journal.Rings(S)).State);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    // #6192: a change dispatched before discovery binds the incarnation must not be the retired ring's only look.
    [Fact]
    public async Task A_retired_ring_seen_before_discovery_binds_is_looked_at_again_without_another_change()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var ring = journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
        journal.CloseRing(S, ring, "ring-retired", "lane-clear");
        source.Activity = new() { UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)), TurnCount = 1 };
        var process = source.Process; source.Process = null;
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("ring-retired", Assert.Single(journal.Rings(S)).State);
        source.Process = process; time.Advance(TimeSpan.FromSeconds(2)); await pump.WhenIdleAsync();
        Assert.Equal("ring-settled", Assert.Single(journal.Rings(S)).State);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }
}
