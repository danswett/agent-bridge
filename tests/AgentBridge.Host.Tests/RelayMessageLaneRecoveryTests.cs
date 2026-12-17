using System.Text.Json;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// S8 (docs/design/relay-store-and-forward-slices.md): the receiving host dies at each point between pulling a relay
// message and the relay retiring it, restarts over only what it saved, and the relay offers the message again. The
// real lane, payload store and journal answer; the journal's lines live in memory so a crash can land between writes.
public sealed class RelayMessageLaneRecoveryTests : IDisposable
{
    public enum Crash { None, BeforePayload, AfterPayload, AfterJournal, AfterAck }

    readonly string root = Path.Combine(Path.GetTempPath(), "relay-recovery-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new();
    readonly List<byte[]> disk = [];
    readonly List<string> typed = [];
    readonly List<string> log = [];
    readonly FakeRelay relay = new();
    Crash crash;

    public RelayMessageLaneRecoveryTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    [WindowsTheory]
    [InlineData(Crash.BeforePayload)]
    [InlineData(Crash.AfterPayload)]
    [InlineData(Crash.AfterJournal)]
    [InlineData(Crash.AfterAck)]
    public async Task A_host_that_dies_at_any_point_re_acknowledges_the_reoffer_with_one_lane_entry_and_types_it_once(Crash point)
    {
        var message = Message(new("agent:sender"), "hello from the relay");
        relay.Queued.Add(message);
        crash = point;
        var (dead, deadLane) = Start();
        var first = await deadLane.TickAsync(CancellationToken.None);
        dead.Dispose();
        crash = Crash.None;

        Assert.Equal(point == Crash.AfterAck ? new RelayLaneTick(true, 1, 1, 0) : new RelayLaneTick(true, 1, 0, 1), first);
        Assert.Equal(point >= Crash.AfterPayload ? 1 : 0, Payloads());
        Assert.Equal(point >= Crash.AfterJournal ? 1 : 0, Enqueued(message.Request));
        // After the ACK the relay retired its copy; a replica that missed the retirement offers it again.
        if (point == Crash.AfterAck) { relay.Queued.Add(message); }

        var (host, lane) = Start();
        Assert.Equal(new RelayLaneTick(true, 1, 1, 0), await lane.TickAsync(CancellationToken.None));
        Assert.Empty(relay.Queued);
        Assert.Equal(message.Request.ToString("D"), Assert.Single(host.ReadQueue("t").Messages).Request);
        Assert.Equal(1, Enqueued(message.Request));
        Assert.Equal(1, Payloads());
        Assert.Empty(typed);

        var scheduler = host.Resolve().Scheduler!;
        await host.Screens.RefreshAsync("t");
        await scheduler.DeliverNextAsync("t");
        Assert.Contains(message.Body, Assert.Single(typed), StringComparison.Ordinal);

        // A reoffer of the typed message is acknowledged from the journal and never typed again.
        relay.Queued.Add(message);
        Assert.Equal(new RelayLaneTick(true, 1, 1, 0), await lane.TickAsync(CancellationToken.None));
        await host.Screens.RefreshAsync("t");
        await scheduler.DeliverNextAsync("t");
        Assert.Single(typed);
        Assert.False(host.HasPending("t"));
        host.Dispose();
    }

    [WindowsTheory]
    [InlineData(Crash.AfterPayload)]
    [InlineData(Crash.AfterJournal)]
    [InlineData(Crash.AfterAck)]
    public async Task A_reoffer_of_a_durable_request_with_another_principal_or_body_fails_and_is_never_acknowledged_or_typed(Crash point)
    {
        var sender = new DeliverySender("agent:sender");
        var message = Message(sender, "the original body");
        relay.Queued.Add(message);
        crash = point;
        var (dead, deadLane) = Start();
        await deadLane.TickAsync(CancellationToken.None);
        dead.Dispose();
        crash = Crash.None;
        relay.Queued.Clear();

        var (host, lane) = Start();
        relay.Queued.Add(message);
        Assert.Equal(new RelayLaneTick(true, 1, 1, 0), await lane.TickAsync(CancellationToken.None));
        var journal = disk.Count;
        var acks = relay.Acks.Count;
        var conflicts = new[] { Message(sender, "a changed body", message.Request), Message(new("agent:impostor"), message.Body, message.Request) };

        // One per pull: the lane already skips a second copy of a request ID within one pull.
        foreach (var conflict in conflicts)
        {
            relay.Queued.Add(conflict);
            Assert.Equal(new RelayLaneTick(true, 1, 0, 1), await lane.TickAsync(CancellationToken.None));
            Assert.Same(conflict, Assert.Single(relay.Queued));
            relay.Queued.Clear();
        }

        Assert.Equal(acks, relay.Acks.Count);
        Assert.Equal(journal, disk.Count);
        Assert.Equal(1, Payloads());
        Assert.Equal(2, log.Count(l => l.Contains($"relay message {message.Request:D}: lane answered Refused (requestReused);", StringComparison.Ordinal)));
        Assert.Equal(message.Request.ToString("D"), Assert.Single(host.ReadQueue("t").Messages).Request);
        var scheduler = host.Resolve().Scheduler!;
        await host.Screens.RefreshAsync("t");
        await scheduler.DeliverNextAsync("t");
        Assert.Contains(message.Body, Assert.Single(typed), StringComparison.Ordinal);
        host.Dispose();
    }

    // After payload, before journal: the restart collects the never-routed payload (#6612), so S8's protection ends there and
    // the first arrival wins; the relay's own same-id request-conflict check is the guard against a conflicting re-offer
    // (docs/design/relay-store-and-forward.md). A stale conflict is refused (authorityChanged) and binds the UUID; a live one
    // queues and types once. Either way the original re-offer is then refused (requestReused): held, never acked or typed.
    [WindowsTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task After_a_restart_collects_the_orphan_payload_the_first_arrival_wins_and_a_conflicting_original_is_held(bool impostor, bool stale)
    {
        var sender = new DeliverySender("agent:sender");
        var message = Message(sender, "the original body");
        relay.Queued.Add(message);
        crash = Crash.AfterPayload;
        var (dead, deadLane) = Start();
        await deadLane.TickAsync(CancellationToken.None);
        dead.Dispose();
        crash = Crash.None;
        relay.Queued.Clear();

        var (host, lane) = Start();
        var conflict = impostor ? Message(new("agent:impostor"), message.Body, message.Request) : Message(sender, "a changed body", message.Request);
        if (stale) { conflict = conflict with { Current = () => false }; }
        relay.Queued.Add(conflict);
        Assert.Equal(stale ? new RelayLaneTick(true, 1, 0, 1) : new RelayLaneTick(true, 1, 1, 0), await lane.TickAsync(CancellationToken.None));
        Assert.Equal(stale ? 0 : 1, relay.Acks.Count);
        relay.Queued.Clear();

        relay.Queued.Add(message);
        Assert.Equal(new RelayLaneTick(true, 1, 0, 1), await lane.TickAsync(CancellationToken.None));
        Assert.Same(message, Assert.Single(relay.Queued));
        Assert.Equal(stale ? 0 : 1, relay.Acks.Count);
        Assert.Equal(1, log.Count(l => l.Contains($"relay message {message.Request:D}: lane answered Refused (requestReused);", StringComparison.Ordinal)));
        var scheduler = host.Resolve().Scheduler!;
        await host.Screens.RefreshAsync("t");
        await scheduler.DeliverNextAsync("t");
        if (stale) { Assert.Empty(typed); }
        else
        {
            Assert.Equal(1, Enqueued(message.Request));
            Assert.Contains(conflict.Body, Assert.Single(typed), StringComparison.Ordinal);
            if (!impostor) { Assert.DoesNotContain(message.Body, typed[0], StringComparison.Ordinal); }
        }
        host.Dispose();
    }

    RelayLaneMessage Message(DeliverySender sender, string body, Guid? request = null)
    {
        var id = request ?? Guid.NewGuid();
        return new(id, "t", sender, body, () => true, () => false,
            Durable: new(id, "t", "t", sender, body, "account", new(42, DateTimeOffset.UnixEpoch), clock.GetUtcNow()));
    }

    // One host run: the lane composition over the saved state, and the relay lane that pulls into it.
    (LaneComposition Host, RelayMessageLane Lane) Start()
    {
        var host = new LaneComposition(
            () => new AgentMessagingSettings { Remote = AgentMessagingSettings.OwnAccount, RemoteSet = true, LaneDelivery = true },
            () => true, new DeliveryGate(clock), new Typist(typed),
            new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), clock), root, log.Add, clock,
            open: Journal, openPriority: () => new(new byte[32], _ => { }, _ => { }), recovery: _ => (() => true, () => false));
        return (host, new RelayMessageLane(relay, new Handoff(host, () => crash), new AckSink(relay, () => crash), log.Add));
    }

    // The same key each run, over only the journal lines that were written before the host died. The after-payload crash
    // fails only the Enqueued record, so any other record the lane may add still lands as it would on a live host.
    DeliveryJournal Journal() => new(new byte[32], line =>
    {
        if (crash == Crash.AfterPayload && Record(line).State == "enqueued") { throw new IOException("the host died before its journal record"); }
        disk.Add(line);
    }, log.Add, [.. disk.Select(Record)]);

    static DeliveryJournalRecord Record(byte[] line) => JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!;

    int Enqueued(Guid request) => disk.Select(Record).Count(r => r.State == "enqueued" && r.Header.Id == request.ToString("D"));

    int Payloads() => Directory.Exists(Path.Combine(root, "delivery-queue")) ? Directory.GetFiles(Path.Combine(root, "delivery-queue"), "*.bin").Length : 0;

    sealed class Handoff(LaneComposition host, Func<Crash> crash) : IRelayLaneHandoff
    {
        public DeliveryOfferStatus Offer(RelayLaneMessage m) => crash() == Crash.BeforePayload
            ? throw new IOException("the host died before saving the payload")
            : host.Offer(m.Request, m.Target, m.Sender, m.Body, m.Current, m.Revoked, durable: m.Durable, verifiedPrincipal: m.VerifiedPrincipal);
    }

    sealed class AckSink(FakeRelay relay, Func<Crash> crash) : IRelayAckSink
    {
        public Task AckAsync(Guid request, CancellationToken cancellation) => crash() == Crash.AfterJournal
            ? throw new IOException("the host died before its acknowledgement reached the relay")
            : relay.AckAsync(request, cancellation);
    }

    sealed class FakeRelay : IRelayPullSource, IRelayAckSink
    {
        public List<RelayLaneMessage> Queued { get; } = [];
        public List<Guid> Acks { get; } = [];
        public Task<IReadOnlyList<RelayLaneMessage>> PullAsync(CancellationToken cancellation) => Task.FromResult<IReadOnlyList<RelayLaneMessage>>([.. Queued]);
        public Task AckAsync(Guid request, CancellationToken cancellation)
        {
            Acks.Add(request);
            Queued.RemoveAll(m => m.Request == request);
            return Task.CompletedTask;
        }
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        // The payload store protects each message with DPAPI.
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "the delivery queue requires DPAPI"; } }
    }

    sealed class Typist(List<string> typed) : ISessionReplier
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null, CancellationToken cancellationToken = default, DeliveryWatch? watch = null)
        {
            if (request.StillCurrent?.Invoke() != true) { return Task.FromResult(new ReplyResult(AnswerOutcome.Refused)); }
            typed.Add(request.HandoffText!());
            return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
        }
    }
}
