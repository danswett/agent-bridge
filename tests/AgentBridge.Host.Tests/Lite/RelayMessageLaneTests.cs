using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class RelayMessageLaneTests
{
    const string Secret = "relay-body-sentinel-7f3c";

    [Fact]
    public async Task A_queued_relay_message_is_handed_to_the_lane_once_with_its_fences_and_acknowledged_only_after_the_lane_queues_it()
    {
        var fenceCalls = 0;
        Func<bool> current = () => { fenceCalls++; return true; };
        Func<bool> revoked = () => { fenceCalls++; return false; };
        var message = Message(current, revoked);
        var relay = new FakeRelay(_ => new(DeliveryOfferState.Queued));
        relay.Queued.Add(message);
        relay.Queued.Add(message);
        var lane = relay.Lane();

        var first = await lane.TickAsync(CancellationToken.None);
        var second = await lane.TickAsync(CancellationToken.None);

        var offered = Assert.Single(relay.Offers);
        Assert.Same(message, offered);
        Assert.Same(current, offered.Current);
        Assert.Same(revoked, offered.Revoked);
        Assert.Equal(0, fenceCalls);
        Assert.Equal(new[] { "pull", $"offer {message.Request:D}", $"ack {message.Request:D}", "pull" }, relay.Events);
        Assert.Equal(new RelayLaneTick(true, 2, 1, 0), first);
        Assert.Equal(new RelayLaneTick(true, 0, 0, 0), second);
        Assert.Empty(relay.Queued);
    }

    [Theory]
    [InlineData("Queued")]
    [InlineData("Delivered")]
    public async Task A_lane_that_holds_the_request_durably_confirms_receipt_and_the_message_is_acknowledged(string state)
    {
        var answer = Enum.Parse<DeliveryOfferState>(state);
        var relay = new FakeRelay(_ => new(answer));
        relay.Queued.Add(Message());

        var tick = await relay.Lane().TickAsync(CancellationToken.None);

        Assert.Equal(1, tick.Acked);
        Assert.Empty(relay.Queued);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Unconfirmed")]
    [InlineData("Refused")]
    [InlineData("Dropped")]
    public async Task A_handoff_the_lane_did_not_durably_queue_is_not_acknowledged_and_stays_queued_at_the_relay(string state)
    {
        var answer = Enum.Parse<DeliveryOfferState>(state);
        var relay = new FakeRelay(_ => new(answer, "Target t: reason.", "someCode"));
        var message = Message();
        relay.Queued.Add(message);

        var tick = await relay.Lane().TickAsync(CancellationToken.None);

        Assert.Equal(new RelayLaneTick(true, 1, 0, 1), tick);
        Assert.Same(message, Assert.Single(relay.Queued));
        Assert.DoesNotContain(relay.Events, e => e.StartsWith("ack", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_refused_handoff_is_retried_with_the_same_request_and_acknowledged_once_when_the_lane_accepts_it()
    {
        var answers = new Queue<DeliveryOfferState>([DeliveryOfferState.Refused, DeliveryOfferState.Queued]);
        var relay = new FakeRelay(_ => new(answers.Dequeue()));
        var message = Message();
        relay.Queued.Add(message);
        var lane = relay.Lane();

        await lane.TickAsync(CancellationToken.None);
        await lane.TickAsync(CancellationToken.None);
        await lane.TickAsync(CancellationToken.None);

        Assert.Equal(2, relay.Offers.Count);
        Assert.All(relay.Offers, o => Assert.Same(message, o));
        Assert.Single(relay.Events, e => e == $"ack {message.Request:D}");
        Assert.Empty(relay.Queued);
    }

    [Fact]
    public async Task A_repeat_tick_while_one_is_still_running_does_not_pull_again()
    {
        var gate = new TaskCompletionSource();
        var relay = new FakeRelay(_ => new(DeliveryOfferState.Queued)) { PullGate = gate.Task };
        relay.Queued.Add(Message());
        var lane = relay.Lane();

        var running = lane.TickAsync(CancellationToken.None);
        var repeat = await lane.TickAsync(CancellationToken.None);
        gate.SetResult();
        var done = await running;

        Assert.Equal(new RelayLaneTick(false, 0, 0, 0), repeat);
        Assert.Equal(1, relay.Pulls);
        Assert.Equal(new RelayLaneTick(true, 1, 1, 0), done);
        Assert.Single(relay.Offers);
    }

    [Fact]
    public async Task A_failing_pull_handoff_or_ack_keeps_the_message_queued_and_never_puts_its_text_in_a_log_or_exception()
    {
        var relay = new FakeRelay(_ => throw new InvalidOperationException(Secret)) { PullFailure = new IOException(Secret) };
        var message = Message();
        relay.Queued.Add(message);
        var lane = relay.Lane();

        var failedPull = await lane.TickAsync(CancellationToken.None);
        relay.PullFailure = null;
        var failedHandoff = await lane.TickAsync(CancellationToken.None);
        relay.Answer = _ => new(DeliveryOfferState.Queued);
        relay.AckFailure = new TimeoutException(Secret);
        var failedAck = await lane.TickAsync(CancellationToken.None);

        Assert.Equal(new RelayLaneTick(true, 0, 0, 0), failedPull);
        Assert.Equal(new RelayLaneTick(true, 1, 0, 1), failedHandoff);
        Assert.Equal(new RelayLaneTick(true, 1, 0, 1), failedAck);
        Assert.Same(message, Assert.Single(relay.Queued));
        Assert.Equal(3, relay.Logs.Count);
        Assert.All(relay.Logs, l => Assert.DoesNotContain(Secret, l, StringComparison.Ordinal));
        Assert.DoesNotContain(Secret, message.ToString(), StringComparison.Ordinal);
        Assert.Contains(message.Request.ToString("D"), message.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failure_during_cancellation_ends_the_tick_without_the_collaborators_exception_or_text()
    {
        using var stop = new CancellationTokenSource();
        var relay = new FakeRelay(_ => new(DeliveryOfferState.Queued)) { PullFailure = new IOException(Secret), CancelOnFailure = stop };
        var message = Message();
        relay.Queued.Add(message);
        var lane = relay.Lane();

        var failedPull = await Assert.ThrowsAsync<OperationCanceledException>(() => lane.TickAsync(stop.Token));
        relay.PullFailure = null;
        relay.AckFailure = new TimeoutException(Secret);
        using var stopAck = new CancellationTokenSource();
        relay.CancelOnFailure = stopAck;
        var failedAck = await Assert.ThrowsAsync<OperationCanceledException>(() => lane.TickAsync(stopAck.Token));
        relay.AckFailure = null;
        relay.CancelOnFailure = null;
        // The only message's handoff cancels and throws: no later iteration would notice the token.
        using var stopHandoff = new CancellationTokenSource();
        relay.Answer = _ => { stopHandoff.Cancel(); throw new InvalidOperationException(Secret); };
        var failedHandoff = await Assert.ThrowsAsync<OperationCanceledException>(() => lane.TickAsync(stopHandoff.Token));

        Assert.All(new[] { failedPull, failedAck, failedHandoff }, e =>
        {
            Assert.Null(e.InnerException);
            Assert.DoesNotContain(Secret, e.ToString(), StringComparison.Ordinal);
        });
        Assert.Same(message, Assert.Single(relay.Queued));
        relay.Answer = _ => new(DeliveryOfferState.Queued);
        Assert.Equal(new RelayLaneTick(true, 1, 1, 0), await lane.TickAsync(CancellationToken.None));
    }

    // #5646: the existing delivery lane, not a fake, answers the handoff. Only the durably queued message is
    // acknowledged; a memory-only offer and one whose live fence fails stay at the relay across a second pull.
    [WindowsFact("durable lane custody uses the Windows journal")]
    public async Task Through_the_real_delivery_lane_a_relay_message_is_offered_once_with_its_fences_and_acknowledged_only_once_durably_queued()
    {
        var root = Path.Combine(Path.GetTempPath(), "relay-lane-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new FakeTimeProvider();
            using var composition = new LaneComposition(
                () => new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = true },
                () => true, new DeliveryGate(clock), new RefusingReplier(), new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), clock),
                root, _ => { }, clock, recovery: _ => (() => true, () => false));
            int currentCalls = 0, revokedCalls = 0;
            var durable = Durable(Message(() => { currentCalls++; return true; }, () => { revokedCalls++; return false; }), clock);
            var memoryOnly = Message();
            var stale = Durable(Message(() => false), clock);
            var relay = new FakeRelay(new LaneCompositionRelayHandoff(composition).Offer);
            relay.Queued.AddRange([durable, durable, memoryOnly, stale]);
            var lane = relay.Lane();

            var first = await lane.TickAsync(CancellationToken.None);
            var second = await lane.TickAsync(CancellationToken.None);

            Assert.Equal(new RelayLaneTick(true, 4, 1, 2), first);
            Assert.Equal(new RelayLaneTick(true, 2, 0, 2), second);
            Assert.Single(relay.Offers, o => o.Request == durable.Request);
            Assert.Single(relay.Events, e => e == $"ack {durable.Request:D}");
            Assert.Equal(new[] { memoryOnly, stale }, relay.Queued);
            Assert.True(currentCalls > 0 && revokedCalls > 0);
            Assert.Equal(DeliveryOfferState.Queued, composition.Status(durable.Request, durable.Target, durable.Sender)!.State);
            Assert.Equal(durable.Request.ToString("D"), Assert.Single(composition.ReadQueue(durable.Target).Messages,
                m => m.Request == durable.Request.ToString("D")).Request);
            Assert.Equal(DeliveryOfferState.Refused, composition.Status(stale.Request, stale.Target, stale.Sender)!.State);
            Assert.All(relay.Logs, l => Assert.DoesNotContain(Secret, l, StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    static RelayLaneMessage Durable(RelayLaneMessage m, TimeProvider clock) => m with
    {
        Durable = new(m.Request, m.Target, m.Target, m.Sender, m.Body, "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow()),
    };

    sealed class RefusingReplier : ISessionReplier
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null) =>
            Task.FromResult(new ReplyResult(AnswerOutcome.Refused));
    }

    static RelayLaneMessage Message(Func<bool>? current = null, Func<bool>? revoked = null) =>
        new(Guid.NewGuid(), "target-session", new DeliverySender("agent:sender"), $"hello {Secret}", current ?? (() => true), revoked);

    sealed class FakeRelay(Func<RelayLaneMessage, DeliveryOfferStatus> answer) : IRelayPullSource, IRelayLaneHandoff, IRelayAckSink
    {
        public List<RelayLaneMessage> Queued { get; } = [];
        public List<RelayLaneMessage> Offers { get; } = [];
        public List<string> Events { get; } = [];
        public List<string> Logs { get; } = [];
        public int Pulls { get; private set; }
        public Task? PullGate { get; init; }
        public Exception? PullFailure { get; set; }
        public Exception? AckFailure { get; set; }
        public CancellationTokenSource? CancelOnFailure { get; set; }
        public Func<RelayLaneMessage, DeliveryOfferStatus> Answer { get; set; } = answer;

        public RelayMessageLane Lane() => new(this, this, this, Logs.Add);

        public async Task<IReadOnlyList<RelayLaneMessage>> PullAsync(CancellationToken cancellation)
        {
            Pulls++;
            Events.Add("pull");
            if (PullGate is not null) { await PullGate; }
            if (PullFailure is not null) { CancelOnFailure?.Cancel(); throw PullFailure; }
            return [.. Queued];
        }

        public DeliveryOfferStatus Offer(RelayLaneMessage message)
        {
            Offers.Add(message);
            Events.Add($"offer {message.Request:D}");
            return Answer(message);
        }

        public Task AckAsync(Guid request, CancellationToken cancellation)
        {
            if (AckFailure is not null) { CancelOnFailure?.Cancel(); throw AckFailure; }
            Events.Add($"ack {request:D}");
            Queued.RemoveAll(m => m.Request == request);
            return Task.CompletedTask;
        }
    }
}
