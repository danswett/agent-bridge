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
        var fence = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => account, () => trusted);
        var (current, revoked) = fence(item);

        Assert.True(current());
        Assert.False(revoked());
        Assert.False(fence(item with { Relay = null }).Current());
        Assert.False(LiteComposition.RecoveryFence(source, LostLaunchRecords, () => account)(item).Current());
        var admission = LiteComposition.RecoveryFence(source, _ => () => true, () => account, () => trusted, admission: true);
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

        source.Process = new(42, DateTimeOffset.UnixEpoch.AddSeconds(1));
        Assert.False(current());
        Assert.True(revoked());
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
            LaneComposition Open() => new(
                () => new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = true },
                () => true, new DeliveryGate(clock), replier, new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), clock),
                root, _ => { }, clock, recovery: LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", () => trusted))
            { RelayAdmission = LiteComposition.RecoveryFence(source, LostLaunchRecords, () => "account", () => trusted, admission: true) };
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
            Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(Target));
            Assert.Contains(Body, Assert.Single(replier.Typed), StringComparison.Ordinal);
            Assert.False(reopened.HasPending(Target));
        }
        finally { Directory.Delete(root, true); }
    }

    static DeliveryQueueItem Item(Guid request, TimeProvider clock) =>
        new(request, Target, Target, new DeliverySender("agent:sender"), Body, "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow());

    static RelayLaneMessage Message(TimeProvider clock)
    {
        var request = Guid.NewGuid();
        return new(request, Target, new DeliverySender("agent:sender"), Body, () => true, Durable: Item(request, clock));
    }

    sealed class Replier : ISessionReplier
    {
        public List<string> Typed { get; } = [];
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
