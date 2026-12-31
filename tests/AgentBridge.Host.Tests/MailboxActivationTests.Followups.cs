using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using System.Text.Json;
using Xunit;

public sealed partial class MailboxActivationTests
{
    LocalChannel ReaderPipe() => InboxReaderRegistrationTests.Pipe(new([new PeerProcess(42, Started, "node.exe")], true));

    void RegisterReader(LocalChannel pipe) =>
        Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(InboxReadOps.HandleRegister(inbox, pipe,
            JsonSerializer.SerializeToElement(new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }), S, Log)));

    void ReadInbox(LocalChannel pipe) => Assert.Null(InboxReadOps.Handle(inbox, pipe, InboxReadOps.Read,
        JsonSerializer.SerializeToElement(new { session = S }), Log).Refused);

    Task ReaderClosed()
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inbox.Readers.Closed += _ => closed.TrySetResult();
        return closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_production_reader_reconnect_wakes_a_settled_hint_but_never_replays_a_pending_ring(bool settled)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        await using var first = ReaderPipe();
        RegisterReader(first); ReadInbox(first); // the MCP order: its reads stay scoped to the registration (#6156)
        await Send(lane, pump, "unread words");
        if (settled)
        {
            source.Activity = new() { UserMessage = console.Sent[0].Text, TurnCount = 1, Turn = "after" };
        }
        time.Advance(TimeSpan.FromSeconds(11)); await pump.WhenIdleAsync();
        Assert.Equal(!settled, lane.HasPending(S));
        if (settled)
        {
            Assert.Equal("ring-settled", Assert.Single(journal!.Rings(S)).State);
            Assert.Equal(time.GetUtcNow().AddMinutes(10), lane.WakeAt(S));
        }
        var version = readerProof.Version(First);
        Assert.NotNull(version);
        var wakes = 0; lane.Offered += _ => wakes++;
        var closed = ReaderClosed(); await first.DisposeAsync(); await closed;
        await using var replacement = ReaderPipe();
        RegisterReader(replacement);
        await pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(version, readerProof.Version(First));
        Assert.Equal(settled ? 1 : 0, wakes);
        Assert.Equal(settled ? 2 : 1, journal!.Rings(S).Length);
        Assert.Equal(settled ? 4 : 2, console.Sent.Count);
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        if (!settled) { Assert.Equal("doorbell-parked", lane.ReadDeferral(S)!.Reason); }
    }

    [Fact]
    public async Task A_production_registration_alone_proves_a_reader_and_live_adverts_and_overlapping_pipes_do_not_wake_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        await using var first = ReaderPipe(); await using var second = ReaderPipe();
        RegisterReader(first);
        Assert.NotNull(readerProof.Version(First));
        await Send(lane, pump, "unread words");
        source.Activity = new() { UserMessage = console.Sent[0].Text, TurnCount = 1, Turn = "after" };
        time.Advance(TimeSpan.FromSeconds(11)); await pump.WhenIdleAsync();
        Assert.Equal("ring-settled", Assert.Single(journal!.Rings(S)).State);
        var version = readerProof.Version(First);
        var due = lane.WakeAt(S); var wakes = 0; lane.Offered += _ => wakes++;
        RegisterReader(first); RegisterReader(second); ReadInbox(second);
        await first.DisposeAsync();
        RegisterReader(second);
        await pump.WhenIdleAsync();
        Assert.Equal(version, readerProof.Version(First)); Assert.Equal(due, lane.WakeAt(S));
        Assert.Equal(0, wakes); Assert.Single(journal!.Rings(S)); Assert.Equal(2, console.Sent.Count);
        var closed = ReaderClosed(); await second.DisposeAsync(); await closed;
        Assert.Null(readerProof.Version(First));
        Assert.Equal(0, wakes);
    }

    // #9085 S3d-2 (Q25 P1): a session refusing input is never probed, so its held mail owes no ring; the first reader proof
    // (its own `inbox wait`) must still wake the pump to file that backlog, with no new mail and nothing typed.
    [AgentBridge.Transport.Tests.WindowsFact("the queue store keeps items under DPAPI")]
    public async Task The_first_reader_proof_of_a_target_refusing_input_wakes_its_held_backlog_into_the_mailbox()
    {
        refusal = "the session runs as administrator";
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "held words");
        Assert.Empty(journal!.Mailbox(S)); Assert.Empty(console.Sent);
        var wakes = 0; lane.Offered += _ => wakes++;
        adverts.Read(First); // what `inbox wait`'s prove=reader does
        await pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, wakes);
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Empty(console.Sent); Assert.Empty(journal.Rings(S));
    }

    // #9085 S3d-2 (Q25 second P1): a restart restores the held head with no in-memory refusal mark, so the wake must rest on
    // the durable head and the target's live refusal; the first proof after the restart still files the backlog.
    [AgentBridge.Transport.Tests.WindowsFact("the queue store keeps items under DPAPI")]
    public async Task After_a_restart_the_first_reader_proof_of_a_target_refusing_input_wakes_its_restored_backlog()
    {
        refusal = "the session runs as administrator";
        var (before, beforePump) = Open(reader: false);
        await Send(before, beforePump, "held words");
        await beforePump.DisposeAsync(); before.Dispose();
        var replay = written.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray();
        var (lane, pump) = Open(reader: false, replay: replay); using var owned = lane; await using var pumping = pump;
        await pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(journal!.Mailbox(S)); Assert.Empty(console.Sent); Assert.Single(journal.PendingRecords(S));
        var wakes = 0; lane.Offered += _ => wakes++;
        adverts.Read(First);
        await pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, wakes);
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Empty(console.Sent); Assert.Empty(journal.Rings(S));
    }

    // #9958 r5112362447: a session refusing input holds its agent fyi notice with no probe, ring or read to wake the lane, so the
    // notice's own expiry must: the pump drops it at its TTL, with nothing typed and no reader proof.
    [AgentBridge.Transport.Tests.WindowsFact("the queue store keeps items under DPAPI")]
    public async Task A_held_notice_to_a_target_refusing_input_still_expires_at_its_ttl()
    {
        refusal = "the session runs as administrator";
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "held notice", priority: "fyi");
        Assert.Single(journal!.PendingRecords(S));
        Assert.Equal(time.GetUtcNow() + MessageRetention.NoticeTtl, lane.WakeAt(S));
        time.Advance(MessageRetention.NoticeTtl); await pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(journal.PendingRecords(S));
        Assert.Null(lane.WakeAt(S));
        Assert.Empty(journal.Mailbox(S)); Assert.Empty(console.Sent); Assert.Empty(journal.Rings(S));
    }

    // #9958 review: a refusal that clears before the first reader proof leaves an unprobed held head with no refusal to
    // point at; the proof must still wake the pump so the backlog is filed rather than stranded until the next send.
    [AgentBridge.Transport.Tests.WindowsFact("the queue store keeps items under DPAPI")]
    public async Task A_refusal_that_clears_before_the_first_reader_proof_still_wakes_the_held_backlog()
    {
        refusal = "the session runs as administrator";
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "held words");
        Assert.Empty(journal!.Mailbox(S)); Assert.Empty(console.Sent);
        refusal = null;
        var wakes = 0; lane.Offered += _ => wakes++;
        adverts.Read(First);
        await pump.WhenIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, wakes);
        // With the refusal gone the lane may file or probe; either way the backlog is no longer held.
        Assert.Empty(journal.PendingRecords(S));
    }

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
        Assert.Equal(MailboxAdmission.Queued, store.Accept(mail, "agent", "fyi"));
        await Send(lane, pump, "typed backlog", priority: "fyi");
        // The fake clock runs the minute sweep at the end of an advance; the last step crosses no sweep, so the migration expires the mail.
        // #6415: the 240-minute setting is only a ceiling; an fyi notice is due at 30 minutes.
        time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1)); time.Advance(TimeSpan.FromSeconds(2)); adverts.Read(First);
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
    public async Task Migration_preserves_live_revocation_and_expires_overdue_fyi_notices_in_its_batch(bool overdue)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, false); ttl = 1;
        var (lane, pump) = Open(reader: false, held: true); using var owned = lane; await using var pumping = pump;
        var revoked = false;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued,         lane.Offer(item.Request, S, item.Sender, item.Body, () => true, () => revoked, priority: new("fyi"), durable: item).State);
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

    [Fact]
    public async Task Reader_proof_alone_does_not_dispatch_or_migrate_a_typed_only_backlog()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        laneBox = (false, true);
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "private words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(item.Request, S, item.Sender, item.Body, () => true, durable: item).State);
        await pump.WhenIdleAsync();
        adverts.Read(First); await pump.WhenIdleAsync();
        Assert.Empty(journal!.Mailbox(S));
        Assert.Single(journal.PendingRecords(S));
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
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

    // Mailbox-default PR2: a read answering the probe wakes the mail it held, which migrates and rings instead of being typed.
    [Fact]
    public async Task A_read_answering_the_probe_moves_the_held_mail_to_the_mailbox_and_rings()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: false); using var owned = lane; await using var pumping = pump;
        await Send(lane, pump, "private words");
        Assert.Equal<(string?, bool)>([(Doorbell.Probe(S), false), ("", true)], console.Sent.Select(s => ((string?)s.Text, s.Enter)));
        adverts.Read(First); await pump.WhenIdleAsync();
        Assert.Equal("mailboxed", Assert.Single(journal!.Mailbox(S)).State);
        Assert.Equal(Doorbell.Format(new(0, 1, 1, 1, S)), console.Sent[2].Text);
        time.Advance(DoorbellRinger.ParkBound - TimeSpan.FromSeconds(1)); source.Change(); await pump.WhenIdleAsync(); // past the probe's window, inside the ring's park bound
        Assert.Empty(typed.Sent); Assert.Empty(journal.PendingRecords(S)); Assert.Equal(4, console.Sent.Count);
    }

}
