using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #5672 (F1): a relay message is held to account, trust, live session, exact process and kill fences at admission,
// safe-point drain and the real RecoveryFence, never to launch records. The target fence here always refuses, as it
// does with restrictions on after a restart lost the launch log.
public sealed class RelayMessageRecoveryFenceTests
{
    const string Target = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa";
    const string Body = "relay recovery body";
    static readonly Func<string, Func<bool>> LostLaunchRecords = _ => () => false;

    [Fact]
    public void The_real_recovery_fence_admits_a_relay_item_on_trust_and_exact_process_without_launch_records()
    {
        var source = new Source();
        string? account = "account";
        var trusted = true;
        var item = Item(Guid.NewGuid(), new FakeTimeProvider()) with { Relay = true };
        var fence = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => account, _ => trusted);
        var (current, revoked) = fence(item);

        Assert.True(current());
        Assert.False(revoked());
        Assert.False(fence(item with { Relay = null }).Current());
        Assert.False(LiteComposition.RecoveryFence(source, LostLaunchRecords, () => account)(item).Current());
        var admission = LiteComposition.RecoveryFence(source, _ => () => true, () => account, _ => trusted, admission: true);
        var legacy = LiteComposition.RecoveryFence(source, _ => () => true, () => account);

        trusted = false;
        Assert.False(current());
        Assert.False(revoked());
        trusted = true;

        source.Asking = true;
        Assert.False(current());
        Assert.False(revoked());
        Assert.True(admission(item).Current());
        Assert.False(admission(item with { Relay = null }).Current());
        source.Asking = false;

        source.Agent = AgentKind.Claude;
        Assert.False(current());
        Assert.False(admission(item).Current());
        Assert.False(revoked());
        Assert.True(legacy(item with { Relay = null }).Current());
        source.Agent = AgentKind.Copilot;

        account = "other";
        Assert.False(current());
        Assert.True(revoked());
        account = "account";

        source.Process = new(42, DateTimeOffset.UnixEpoch.AddMilliseconds(400)); // #8927: a restart's re-estimate keeps it
        Assert.True(current());
        Assert.False(revoked());
        // #8939 design note: the same pid with a start outside the slack is held (not current), never revoked; only another pid revokes.
        source.Process = new(42, DateTimeOffset.UnixEpoch.AddSeconds(2));
        Assert.False(current());
        Assert.False(revoked());
        source.Process = new(43, DateTimeOffset.UnixEpoch);
        Assert.False(current());
        Assert.True(revoked());
    }

    // O1 follow-up (reader P1, #7051): the production relay trust the restart fence uses. A held relay item is current only while its
    // sender host stays pinned (cleared: held; pinned again: current), and the saved item, not some other, is what is judged.
    [Fact]
    public void After_a_restart_a_held_relay_item_types_only_while_its_sender_host_is_still_pinned()
    {
        var source = new Source();
        var item = Item(Guid.NewGuid(), new FakeTimeProvider()) with { Relay = true, Sender = new DeliverySender("agent:" + SenderHost + "/s-1") };
        var pins = new Pins(SenderHost);
        var on = true;
        var fence = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account",
            LiteComposition.RelayTrust(() => on, () => true, pins))(item);

        Assert.True(fence.Current());
        pins.Pinned = [];
        Assert.False(fence.Current());
        Assert.False(fence.Revoked());
        pins.Pinned = [SenderHost];
        Assert.True(fence.Current());
        on = false;
        Assert.False(fence.Current());
        on = true;
        Assert.False(LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", LiteComposition.RelayTrust(() => true, () => true, pins))
            (item with { Sender = new DeliverySender("agent:" + new string('b', 32) + "/s-1") }).Current());
    }

    // The production wiring: LiteComposition.Create's restart fence judges relay trust by RelayTrust over this account's pinned own peers.
    [Fact]
    public void The_hosts_restart_fence_uses_the_relay_trust_over_the_accounts_pinned_own_peers()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var gate = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Lite", "LiteReplyGate.cs"));
        Assert.Matches(@"var trusted = RelayTrust\(modeOn, \(\) => fenceSettings\(\)\.RemoteEnabled, new OwnLitePeers\(new OwnPeers\(folder, modeOn, account\)\)\);\s+var recovery = RecoveryFence\(source, targetFence, account, trusted\);", gate);
    }

    static readonly string SenderHost = new('a', 32);

    sealed class Pins(params string[] pinned) : ILitePeers
    {
        public string[] Pinned = pinned;
        public bool TryFind(string deviceId, out LitePeer peer)
        { peer = Pinned.Contains(deviceId) ? new LitePeer(deviceId, new byte[65], "peer") : null!; return peer is not null; }
        public IReadOnlyList<LitePeer> All() => [.. Pinned.Select(p => new LitePeer(p, new byte[65], "peer"))];
    }

    [WindowsFact("durable lane custody uses the Windows journal")]
    public async Task A_relay_message_is_fenced_at_admission_and_drain_and_still_drains_after_a_restart_that_lost_launch_records()
    {
        var root = Path.Combine(Path.GetTempPath(), "relay-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider();
            var source = new Source();
            var replier = new Replier();
            var trusted = true;
            var gate = new DeliveryGate(clock);
            LaneComposition Open() => new(
                () => new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = true },
                () => true, gate, replier, new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), clock),
                root, _ => { }, clock, recovery: LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => trusted))
            {
                RelayAdmission = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => trusted, admission: true),
                OpenMailbox = (journal, _) => Mailbox(root, journal, clock, source, replier, gate,
                    LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => trusted), proven: false),
            };
            var message = Message(clock);

            using (var first = Open())
            {
                var handoff = new LaneCompositionRelayHandoff(first);
                Assert.Equal(DeliveryOfferState.Refused, handoff.Offer(Message(clock) with { Durable = null }).State);
                trusted = false;
                Assert.Equal(DeliveryOfferState.Refused, handoff.Offer(Message(clock)).State);
                trusted = true;
                source.Asking = true;
                Assert.Equal(DeliveryOfferState.Queued, handoff.Offer(message).State);
                Assert.True(Assert.Single(new DeliveryQueueStore(root).ReadAll(_ => { })).Relay);
                source.Asking = false;

                trusted = false;
                await first.Screens.RefreshAsync(Target);
                Assert.NotEqual(LaneResult.HandedOff, await first.Resolve().Scheduler!.DeliverNextAsync(Target));
                Assert.Empty(replier.Typed);
                trusted = true;
            }

            using var reopened = Open();
            var scheduler = reopened.Resolve().Scheduler!;
            Assert.Equal(DeliveryOfferState.Queued, reopened.Status(message.Request, Target, message.Sender)!.State);
            source.Asking = true;
            await reopened.Screens.RefreshAsync(Target);
            Assert.NotEqual(LaneResult.HandedOff, await scheduler.DeliverNextAsync(Target));
            Assert.Empty(replier.Typed);
            Assert.True(reopened.HasPending(Target));

            source.Asking = false;
            // Mailbox-default PR2: the unproven reader gets its probe first. Owner HOLD (Dec 13 12:50 PT): with no read the relay message
            // is held, never typed as a fallback however long the window has closed; it stays queued for the reader.
            Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(Target));
            Assert.Empty(replier.Typed);
            clock.Advance(TimeSpan.FromMinutes(30));
            await reopened.Screens.RefreshAsync(Target);
            await scheduler.DeliverNextAsync(Target); // the 10-minute re-probe, never the message
            Assert.Empty(replier.Typed);
            Assert.Equal(DeliveryOfferState.Queued, reopened.Status(message.Request, Target, message.Sender)!.State); // held for the reader
        }
        finally { Directory.Delete(root, true); }
    }

    [WindowsFact("durable mailbox custody uses the Windows journal")]
    public Task A_relay_offer_and_same_ID_resend_during_a_question_are_mailboxed_and_wait_through_restart() =>
        MailboxDelay(asking: true);

    [WindowsFact("durable mailbox custody uses the Windows journal")]
    public Task A_relay_offer_during_a_draft_is_mailboxed_and_waits_through_restart() =>
        MailboxDelay(asking: false);

    static async Task MailboxDelay(bool asking)
    {
        var root = Path.Combine(Path.GetTempPath(), "relay-mailbox-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider();
            var source = new Source { Asking = asking };
            var draft = !asking;
            var replier = new Replier();
            var gate = new DeliveryGate(clock);
            var recovery = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true);
            MailboxDelivery? mail = null;
            DeliveryJournal? opened = null;
            LaneComposition Open() => new(() => new AgentMessagingSettings { LaneDelivery = true }, () => true,
                gate, replier, new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, !draft)), clock),
                root, _ => { }, clock, recovery: recovery)
            {
                RelayAdmission = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true, admission: true),
                OpenMailbox = (journal, _) => { opened = journal; return mail = Mailbox(root, journal, clock, source, replier, gate, recovery); },
            };
            var message = Message(clock);

            async Task Waiting(LaneComposition lane)
            {
                await lane.Screens.RefreshAsync(Target);
                Assert.Equal(LaneResult.Waiting, await lane.Resolve().Scheduler!.DeliverNextAsync(Target));
                Assert.Empty(replier.Typed);
                Assert.Empty(replier.Bells);
                Assert.True(lane.HasPending(Target));
            }

            using (var first = Open())
            {
                var handoff = new LaneCompositionRelayHandoff(first);
                Assert.Equal(DeliveryOfferState.Queued, handoff.Offer(message).State);
                Assert.Equal(DeliveryOfferState.Queued, handoff.Offer(message).State);
                Assert.Equal(message.Request, Assert.Single(opened!.Mailbox(Target)).Id);
                Assert.True(Assert.Single(new DeliveryQueueStore(root).ReadAll(_ => { })).Relay);
                if (asking) { Assert.False(mail!.Readable(message.Request, () => false)); }
                await Waiting(first);
            }

            using var reopened = Open();
            var scheduler = reopened.Resolve().Scheduler!;
            Assert.Equal(DeliveryOfferState.Queued, reopened.Status(message.Request, Target, message.Sender)!.State);
            await Waiting(reopened);
            source.Asking = false;
            draft = false;
            await reopened.Screens.RefreshAsync(Target);
            Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(Target));
            Assert.Contains("--session-id " + FleetSessionId.Short(Target), Assert.Single(replier.Bells), StringComparison.Ordinal);
            Assert.Empty(replier.Typed);
            Assert.Equal(Body, new DeliveryQueueStore(root).TryLoad(message.Request)!.Body);
            Assert.False(reopened.HasPending(Target));
        }
        finally { Directory.Delete(root, true); }
    }

    // #8927 review: the production mail recovery wiring (MailRecovery over RecoveryFence). Mail whose live process has the same pid but a
    // start outside StartSlack is held, never dropped as revoked, even when another pass judges it; only another pid revokes it.
    [Fact]
    public void Mailboxed_mail_on_a_same_pid_start_mismatch_is_held_and_only_another_pid_drops_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(Path.GetTempPath(), "relay-mailbox-hold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider(); var source = new Source(); var replier = new Replier(); var gate = new DeliveryGate(clock);
            var recovery = LiteComposition.MailRecovery(LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true), () => null, () => true);
            MailboxDelivery? mail = null; DeliveryJournal? opened = null;
            using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true, gate, replier,
                new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, false)), clock), root, _ => { }, clock, recovery: recovery)
            {
                RelayAdmission = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true, admission: true),
                OpenMailbox = (journal, _) => { opened = journal; return mail = Mailbox(root, journal, clock, source, replier, gate, recovery); },
            };
            Assert.Equal(DeliveryOfferState.Queued, new LaneCompositionRelayHandoff(lane).Offer(Message(clock)).State);
            Assert.Equal("mailboxed", Assert.Single(opened!.Mailbox(Target)).State);
            source.Process = new(42, DateTimeOffset.UnixEpoch.AddSeconds(2));
            Assert.False(mail!.Authorized(Target));
            Assert.Equal("mailboxed", Assert.Single(opened.Mailbox(Target)).State);
            source.Process = new(43, DateTimeOffset.UnixEpoch);
            Assert.False(mail.Authorized(Target));
            Assert.Equal("revoked", Assert.Single(opened.Mailbox(Target)).Reason);
        }
        finally { Directory.Delete(root, true); }
    }

    // #10188: the sender's explicit revocation latches on the inherited-relay path too, so mail a newer incarnation inherits is not
    // authorized again when the sender's revocation callback later turns false.
    [Fact]
    public void Inherited_relay_mail_keeps_its_senders_revocation_once_seen()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(Path.GetTempPath(), "relay-mailbox-latch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider(); var source = new Source(); var replier = new Replier(); var gate = new DeliveryGate(clock);
            var recovery = LiteComposition.MailRecovery(LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true), () => null, () => true);
            MailboxDelivery? mail = null; var revoked = false;
            using var lane = new LaneComposition(() => new AgentMessagingSettings { LaneDelivery = true }, () => true, gate, replier,
                new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, false)), clock), root, _ => { }, clock, recovery: recovery)
            {
                RelayAdmission = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true, admission: true),
                OpenMailbox = (journal, _) => mail = Mailbox(root, journal, clock, source, replier, gate, recovery,
                    inherit: (_, _) => (() => true, () => false)),
            };
            Assert.Equal(DeliveryOfferState.Queued, new LaneCompositionRelayHandoff(lane).Offer(Message(clock) with { Revoked = () => revoked }).State);
            source.Process = new(44, DateTimeOffset.UnixEpoch.AddSeconds(5));
            Assert.True(mail!.Authorized(Target));
            revoked = true;
            Assert.False(mail.Authorized(Target));
            revoked = false;
            Assert.False(mail.Authorized(Target));
        }
        finally { Directory.Delete(root, true); }
    }

    // #8927 review: mail recorded at start T (filed, or migrated from the typed lane after a restart) is owed its doorbell by the live
    // proven incarnation a restarted host re-estimates at T+400 ms, with no fresh send or manual read.
    [Theory, InlineData(false), InlineData(true)]
    public async Task Mail_recorded_at_a_skewed_start_rings_the_live_proven_incarnation_after_a_restart(bool migrate)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(Path.GetTempPath(), "relay-mailbox-skew-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider(); var source = new Source(); var replier = new Replier(); var gate = new DeliveryGate(clock);
            var recovery = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true);
            var (mode, draft) = (migrate ? MessageDeliverySettings.Off : MessageDeliverySettings.All, true);
            DeliveryJournal? opened = null;
            LaneComposition Open() => new(() => new AgentMessagingSettings { LaneDelivery = true }, () => true, gate, replier,
                new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, !draft)), clock), root, _ => { }, clock, recovery: recovery)
            {
                RelayAdmission = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", _ => true, admission: true),
                MailboxOff = () => MailboxDelivery.IsOff(mode),
                OpenMailbox = (journal, _) => { opened = journal; return Mailbox(root, journal, clock, source, replier, gate, recovery, mode: () => mode); },
            };
            var message = Message(clock);
            using (var first = Open())
            {
                Assert.Equal(DeliveryOfferState.Queued, new LaneCompositionRelayHandoff(first).Offer(message).State);
                await first.Screens.RefreshAsync(Target);
                Assert.Equal(LaneResult.Waiting, await first.Resolve().Scheduler!.DeliverNextAsync(Target));
                Assert.Equal(migrate ? 0 : 1, opened!.Mailbox(Target).Count());
            }
            (source.Process, mode, draft) = (new(42, DateTimeOffset.UnixEpoch.AddMilliseconds(400)), MessageDeliverySettings.All, false);
            using var reopened = Open();
            var scheduler = reopened.Resolve().Scheduler!;
            await reopened.Screens.RefreshAsync(Target);
            for (var pass = 0; pass < 3 && replier.Bells.Count == 0; pass++) { await scheduler.DeliverNextAsync(Target); }
            Assert.Contains("--session-id " + FleetSessionId.Short(Target), Assert.Single(replier.Bells), StringComparison.Ordinal);
            Assert.Empty(replier.Typed);
            Assert.Equal(message.Request, Assert.Single(opened!.Mailbox(Target)).Id);
        }
        finally { Directory.Delete(root, true); }
    }

    static MailboxDelivery Mailbox(string root, DeliveryJournal journal, TimeProvider clock, Source source, Replier replier, DeliveryGate gate,
        Func<DeliveryQueueItem, (Func<bool> Current, Func<bool> Revoked)> recovery, bool proven = true, Func<string>? mode = null,
        Func<MailboxEntry, bool, (Func<bool> Current, Func<bool> Revoked)?>? inherit = null)
    {
        var queue = new DeliveryQueueStore(root);
        var store = new MailboxStore(root, journal, queue, _ => { }, clock);
        var adverts = new Doors();
        var readers = new ProvenReaderGate(adverts);
        var process = source.Process!;
        var target = new DoorbellTarget(Target, process.Id, process.StartedAt!.Value.UtcTicks);
        if (proven) { adverts.Prove(target); }
        return new(mode ?? (() => MessageDeliverySettings.All), _ => source.Agent, _ => false, readers, store,
            new DoorbellRinger(store, journal, replier, clock, _ => { }, gate), journal, _ => 0,
            entry => queue.TryLoad(entry.Id) is { } item ? recovery(item) : null, _ => new HashSet<Guid>())
        {
            Time = clock, Inherit = inherit,
            Current = inherit is null ? _ => target : _ => new DoorbellTarget(Target, source.Process!.Id, source.Process.StartedAt!.Value.UtcTicks),
        };
    }

    sealed class Doors : IInboxReaderAdverts
    {
        public event Action<InboxReaderAdvert>? Advertised;
        public event Action<DoorbellTarget>? Closed { add { } remove { } }
        public void Prove(DoorbellTarget target) => Advertised?.Invoke(new(target, ProvenReaderGate.Capability, ["read"]));
    }

    static DeliveryQueueItem Item(Guid request, TimeProvider clock) =>
        new(request, Target, Target, new DeliverySender("agent:sender"), Body, "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());

    static RelayLaneMessage Message(TimeProvider clock)
    {
        var request = Guid.NewGuid();
        return new(request, Target, new DeliverySender("agent:sender"), Body, () => true, Durable: Item(request, clock));
    }

    sealed class Replier : ISessionReplier, IDoorbellComposer
    {
        public List<string> Typed { get; } = [];
        public List<string> Bells { get; } = [];
        public DoorbellKeys Type(string session, string text, Func<bool> paste, Func<bool> enter)
        {
            if (!paste() || !enter()) { return DoorbellKeys.NotTyped; }
            Bells.Add(text);
            return DoorbellKeys.Submitted;
        }
        public bool? SubmitOwnPrefix(string session, string text, Func<bool> enter) => false;
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            if (request.StillCurrent?.Invoke() == false)
            { return Task.FromResult(new ReplyResult(AnswerOutcome.Stale, "changed") { KeyDisposition = ReplyKeyDisposition.NoKeysSent }); }
            var text = request.HandoffText?.Invoke() ?? request.Text!;
            request.KeysGoing?.Invoke();
            Typed.Add(text);
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered, "typed") { KeyDisposition = ReplyKeyDisposition.MayHaveBeenSent });
        }
    }

    sealed class Source : ISessionSource
    {
        public SessionProcess? Process { get; set; } = new(42, DateTimeOffset.UnixEpoch);
        public bool Asking { get; set; }
        public AgentKind Agent { get; set; } = AgentKind.Copilot;
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public Session? Get(string id) => id == Target && Process is { } process ? new()
        {
            Id = id, Agent = this.Agent, Status = Asking ? SessionStatus.Waiting : SessionStatus.Idle, StatusSince = DateTimeOffset.UnixEpoch,
            UpdatedAt = DateTimeOffset.UnixEpoch, ProcessId = process.Id, Activity = new Activity(),
            Question = Asking ? new Question { Id = "q", Kind = QuestionKind.Approval, Message = "Run it?", AskedAt = DateTimeOffset.UnixEpoch } : null,
        } : null;
        public SessionProcess? ProcessOf(string id) => id == Target ? Process : null;
        public IReadOnlyList<Session> Snapshot() => Get(Target) is { } live ? [live] : [];
        public SessionList List(string? cursor = null) => new(Snapshot(), Revision);
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
