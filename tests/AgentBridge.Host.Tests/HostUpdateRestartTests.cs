using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U1 (#6635), no-restart-update-architecture.md §5a: the target host drops mid-send and mid-launch and comes back.
// Real: AgentLiteSender's relay route (RelayMessageSender + the durable RelayMessageOutbox) and the receiving host's
// RelayMessageLane; LaunchStartQueue for launch turns. Fake, pending their lanes: the relay queue, the receiver's durable
// journal with its injector evidence, the outbox retry driver, and the durable launch queue with its process evidence.
// Each Broken row runs a deliberately wrong fake and must show the violation the healthy rows rule out (red-first).
public sealed class HostUpdateRestartTests : IDisposable
{
    public enum Drop { BeforeEffect, JustBeforeEffect, AfterEffectBeforeJournal, AfterJournal }
    public enum Broken { None, ReceiverNoDedup, OutboxNewId, LaunchRelaunch }

    const string Account = "123", Session = "agent_bridge_00000000000000b2";
    static readonly byte[] OwnStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly AgentCredential Caller = new("cred-1", "agent-a1", "launch", 1, DateTimeOffset.UnixEpoch, "s", 0, [], DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue);
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-host-restart-" + Guid.NewGuid().ToString("N"));
    readonly P256KeyPair target = P256KeyPair.Generate();
    readonly System.Security.Cryptography.ECDsa signKey = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    string Target => Wire.DeviceId(target.Public);

    public void Dispose()
    {
        target.Dispose(); signKey.Dispose();
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
    }

    sealed class HostDropped : Exception;

    sealed class Mode : ILiteMode
    {
        public bool On => true;
        public long KillEpoch => 0;
        public void TurnOff(string why) { }
        public void RaiseEpoch(long epoch) { }
    }
    sealed class NoLink : ILiteLink
    {
        public string Self => Wire.DeviceId(OwnStatic);
        public string Account => HostUpdateRestartTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [];
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct) => throw new LitePeerOfflineException("relay route only");
    }

    // FAKE relay: holds each put by request id until the target host acknowledges it, whether or not that host is up.
    sealed class Relay(P256KeyPair targetKey) : IRelayMessagePut, IRelayPullSource, IRelayAckSink
    {
        public readonly List<Guid> Puts = [];
        readonly Dictionary<Guid, RelayOutboxMessage> held = [];
        readonly HashSet<Guid> acked = [];
        public Task<RelayMessageReceipt> PutAsync(RelayOutboxMessage message, CancellationToken ct)
        {
            var b = message.Binding;
            Puts.Add(b.Request);
            held.TryAdd(b.Request, message);
            var c = new RelayMessageCorrelation(b.Account, b.TargetHost, b.Request, b.TargetSession);
            return Task.FromResult<RelayMessageReceipt>(acked.Contains(b.Request) ? new RelayMessageAtHost(c) : new RelayMessageQueued(c));
        }
        public Task<IReadOnlyList<RelayLaneMessage>> PullAsync(CancellationToken cancellation) =>
            Task.FromResult<IReadOnlyList<RelayLaneMessage>>([.. held.Values.Where(m => !acked.Contains(m.Binding.Request)).Select(m =>
                new RelayLaneMessage(m.Binding.Request, m.Binding.TargetSession, new DeliverySender(m.Binding.SenderPrincipal),
                    Text(DurableMessageCapsule.Open(m.Capsule, m.Binding, targetKey)), () => true))]);
        // The capsule plaintext is O1 evidence: version, envelope length, envelope, then the text.
        static string Text(byte[] p) { var n = (p[1] << 8) | p[2]; return System.Text.Encoding.UTF8.GetString(p, 3 + n, p.Length - 3 - n); }
        public Task AckAsync(Guid request, CancellationToken cancellation) { acked.Add(request); return Task.CompletedTask; }
    }

    // FAKE durable receiver journal plus the injector's own record of what it typed (the evidence). Survives a host restart.
    sealed class ReceiverDisk
    {
        public readonly Dictionary<Guid, string> Journal = [];
        public readonly List<(Guid Request, string Text)> Typed = [];
        public bool EvidenceReadable = true;
    }

    // FAKE receiving host's lane handoff, one per host incarnation; it drops (throws) once at `drop`.
    sealed class ReceiverHost(ReceiverDisk disk, Drop? drop, bool dedup) : IRelayLaneHandoff
    {
        public DeliveryOfferStatus Offer(RelayLaneMessage m)
        {
            if (dedup && disk.Journal.TryGetValue(m.Request, out var state))
            {
                if (state == "typed") { return new(DeliveryOfferState.Delivered); }
                // Intent without an outcome: the keys may have gone. Resolve from evidence, else stay unconfirmed.
                if (!disk.EvidenceReadable) { return new(DeliveryOfferState.Unconfirmed); }
                if (disk.Typed.Any(t => t.Request == m.Request)) { disk.Journal[m.Request] = "typed"; return new(DeliveryOfferState.Delivered); }
            }
            disk.Journal[m.Request] = "intent";
            if (drop == Drop.JustBeforeEffect) { throw new HostDropped(); }
            disk.Typed.Add((m.Request, m.Body));
            if (drop == Drop.AfterEffectBeforeJournal) { throw new HostDropped(); }
            disk.Journal[m.Request] = "typed";
            if (drop == Drop.AfterJournal) { throw new HostDropped(); }
            return new(DeliveryOfferState.Delivered);
        }
    }

    [WindowsTheory]
    [InlineData(Drop.BeforeEffect, true, Broken.None, "")]
    [InlineData(Drop.JustBeforeEffect, true, Broken.None, "")]
    [InlineData(Drop.AfterEffectBeforeJournal, true, Broken.None, "")]
    [InlineData(Drop.AfterJournal, true, Broken.None, "")]
    // No evidence: the re-offer is never retyped; it stays unconfirmed at the host and queued (custody) for the sender.
    [InlineData(Drop.AfterEffectBeforeJournal, false, Broken.None, "")]
    [InlineData(Drop.AfterJournal, true, Broken.ReceiverNoDedup, "typed 2 times")]
    [InlineData(Drop.AfterEffectBeforeJournal, true, Broken.ReceiverNoDedup, "typed 2 times")]
    [InlineData(Drop.BeforeEffect, true, Broken.OutboxNewId, "typed 2 times;retried under another id;the id was never acknowledged")]
    public async Task A_message_survives_a_host_drop_and_is_typed_once_under_its_id(Drop drop, bool evidence, Broken broken, string violations)
    {
        var relay = new Relay(target);
        var disk = new ReceiverDisk { EvidenceReadable = evidence };
        var request = Guid.NewGuid();
        var input = new LiteSendInput(Target, Session, "hello across the update", Request: request.ToString("D"));
        using var outbox = new RelayMessageOutbox(folder, Assert.Fail);
        var sender = new AgentLiteSender(new Mode(), new NoLink(), _ => true, () => (new EcdsaEnvelopeSigner(signKey), []), OwnStatic, ackTimeout: TimeSpan.FromSeconds(5))
        { Relay = new RelayMessageSender(outbox, _ => (target.Public, 1), relay, watchEvery: TimeSpan.FromMilliseconds(20)) };
        List<LiteOutcome> window = [];
        // FAKE outbox retry driver: re-sends every request the real outbox still holds; the broken one mints a new id.
        async Task<LiteOutcome> Retry()
        {
            Assert.Single(outbox.Pending(), m => m.Binding.Request == request);
            return await sender.SendAsync(Caller, broken == Broken.OutboxNewId ? input with { Request = Guid.NewGuid().ToString("D") } : input, default);
        }
        Task<RelayLaneTick> Tick(Drop? at) =>
            new RelayMessageLane(relay, new ReceiverHost(disk, at, broken != Broken.ReceiverNoDedup), relay, _ => { }).TickAsync(default);

        window.Add(await sender.SendAsync(Caller, input, default));
        if (drop != Drop.BeforeEffect) { Assert.Equal(0, (await Tick(drop)).Acked); }
        window.Add(await Retry());
        await Tick(null);
        await Tick(null);
        var after = await Retry();

        // While the host is away the sender is told queued (the relay holds it), never refused or lost.
        Assert.All(window, o => Assert.Equal(new LiteOutcome(LiteKind.Queued, null, o.Request), o));
        Assert.Equal(evidence ? "typed" : "intent", disk.Journal[request]);
        List<string> found = [];
        if (disk.Typed.Count != 1) { found.Add($"typed {disk.Typed.Count} times"); }
        if (relay.Puts.Any(p => p != request) || disk.Typed.Any(t => t.Request != request)) { found.Add("retried under another id"); }
        if ((after.Kind, after.Code) != (LiteKind.Queued, evidence ? "delivered-to-host" : null)) { found.Add("the id was never acknowledged"); }
        Assert.Equal(violations, string.Join(";", found));
    }

    // Exact launch identity (roster-launch-request-index.md:29-48): equal UUIDs under another scope, caller or machine differ.
    public sealed record LaunchKey(string Scope, string CallerScopeKey, string Machine, Guid RequestId)
    {
        public Guid QueueKey => new(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            string.Join("\n", Scope, CallerScopeKey, Machine, RequestId.ToString("D"))))[..16]);
    }

    // FAKE durable launch queue (caller-side admission and target journal) and the process table it reads as evidence.
    sealed class LaunchDisk
    {
        public readonly Dictionary<LaunchKey, (string State, DateTimeOffset Until)> Journal = [];
        public readonly List<LaunchKey> Processes = [];
        public bool EvidenceReadable = true;
        public string Status(LaunchKey key) => !Journal.TryGetValue(key, out var e) ? "unknown"
            : e.State is "started" or "hold" ? e.State : "pending: host updating";
    }

    // The target host's launch path for one incarnation: the REAL LaunchStartQueue orders and blocks turns; a fake starts.
    sealed class LaunchHost(LaunchDisk disk, TimeProvider time, Drop? drop, bool fenced) : IDisposable
    {
        public readonly LaunchStartQueue Queue = new(time);
        public async Task RunAsync(LaunchKey key)
        {
            using var turn = await Queue.EnterAsync(key.QueueKey);
            var (state, until) = disk.Journal[key];
            if (fenced && state is "started" or "hold") { return; }
            // A different id cannot overlap an unresolved launch's effects on its machine: it waits fenced behind it.
            if (fenced && disk.Journal.Any(e => e.Key != key && e.Key.Machine == key.Machine && e.Value.State == "hold")) { disk.Journal[key] = ("fenced", until); return; }
            // A reused id past its retention is not recovery: HOLD, never a fresh start.
            if (fenced && until <= time.GetUtcNow()) { disk.Journal[key] = ("hold", until); return; }
            if (fenced && state == "intent")
            {
                if (!disk.EvidenceReadable) { disk.Journal[key] = ("hold", until); return; }
                if (disk.Processes.Contains(key)) { disk.Journal[key] = ("started", until); return; }
            }
            disk.Journal[key] = ("intent", until);
            if (drop == Drop.JustBeforeEffect) { throw new HostDropped(); }
            disk.Processes.Add(key);
            if (drop == Drop.AfterEffectBeforeJournal) { throw new HostDropped(); }
            disk.Journal[key] = ("started", until);
            if (drop == Drop.AfterJournal) { throw new HostDropped(); }
        }
        public void Dispose() => Queue.Dispose();
    }

    static readonly LaunchKey Launch = new("fleet", "caller-scope-a", "machine-b", Guid.Parse("6b1f6c34-9f61-4f0e-8a51-2f4f3d6a0c11"));

    [Theory]
    [InlineData(Drop.BeforeEffect, true, Broken.None, "")]
    [InlineData(Drop.JustBeforeEffect, true, Broken.None, "")]
    [InlineData(Drop.AfterEffectBeforeJournal, true, Broken.None, "")]
    [InlineData(Drop.AfterJournal, true, Broken.None, "")]
    // No process evidence: the ambiguous request HOLDs with its identity, never relaunched.
    [InlineData(Drop.AfterEffectBeforeJournal, false, Broken.None, "")]
    [InlineData(Drop.AfterEffectBeforeJournal, true, Broken.LaunchRelaunch, "launched 2 times")]
    [InlineData(Drop.AfterJournal, true, Broken.LaunchRelaunch, "launched 2 times")]
    public async Task A_launch_queued_across_a_host_drop_runs_once_under_its_request_id(Drop drop, bool evidence, Broken broken, string violations)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var disk = new LaunchDisk { EvidenceReadable = evidence };
        var fenced = broken != Broken.LaunchRelaunch;
        disk.Journal[Launch] = ("queued", time.GetUtcNow() + TimeSpan.FromHours(1));
        List<string> seen = [];

        using (var first = new LaunchHost(disk, time, drop, fenced))
        {
            if (drop == Drop.BeforeEffect)
            {
                // The update fence is up: the turn waits in the real queue, then the host goes away under it.
                first.Queue.SetBlocked(true);
                var waiting = first.RunAsync(Launch);
                Assert.Equal(1, first.Queue.Position(Launch.QueueKey)?.Position);
                seen.Add(disk.Status(Launch));
                first.Dispose();
                await Assert.ThrowsAsync<ObjectDisposedException>(() => waiting);
            }
            else { await Assert.ThrowsAsync<HostDropped>(() => first.RunAsync(Launch)); }
        }
        seen.Add(disk.Status(Launch));

        using var back = new LaunchHost(disk, time, null, fenced);
        back.Queue.SetBlocked(true);
        var run = back.RunAsync(Launch);
        // The same request id cannot take a second turn beside its own.
        await Assert.ThrowsAsync<InvalidOperationException>(() => back.Queue.EnterAsync(Launch.QueueKey));
        seen.Add(disk.Status(Launch));
        back.Queue.SetBlocked(false);
        await run;

        Assert.All(seen, s => Assert.True(s is "pending: host updating" or "started", s));
        Assert.Equal(evidence || !fenced ? "started" : "hold", disk.Status(Launch));
        List<string> found = [];
        if (disk.Processes.Count != 1) { found.Add($"launched {disk.Processes.Count} times"); }
        if (disk.Processes.Any(k => k != Launch)) { found.Add("launched under another id"); }
        Assert.Equal(violations, string.Join(";", found));
    }

    [Fact]
    public async Task A_new_id_or_a_reused_expired_id_is_never_recovery_of_a_held_launch()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var disk = new LaunchDisk { EvidenceReadable = false };
        disk.Journal[Launch] = ("intent", time.GetUtcNow() + TimeSpan.FromHours(1));
        disk.Processes.Add(Launch);
        using var host = new LaunchHost(disk, time, null, fenced: true);
        await host.RunAsync(Launch);
        Assert.Equal("hold", disk.Status(Launch));

        // A new id neither resolves nor clears the held one, nor overlaps its effects: it waits fenced behind it.
        var fresh = Launch with { RequestId = Guid.NewGuid() };
        disk.Journal[fresh] = ("queued", time.GetUtcNow() + TimeSpan.FromHours(1));
        await host.RunAsync(fresh);
        Assert.Equal(("hold", "pending: host updating"), (disk.Status(Launch), disk.Status(fresh)));
        Assert.NotEqual(Launch.QueueKey, (Launch with { CallerScopeKey = "caller-scope-b" }).QueueKey);

        // Reusing an id once its retention has expired is not recovery either: held, not started again.
        var done = Launch with { Machine = "machine-c", RequestId = Guid.NewGuid() };
        disk.Journal[done] = ("queued", time.GetUtcNow() + TimeSpan.FromHours(1));
        await host.RunAsync(done);
        time.Advance(TimeSpan.FromHours(2));
        disk.Journal[done] = ("queued", disk.Journal[done].Until);
        await host.RunAsync(done);
        Assert.Equal("hold", disk.Status(done));
        Assert.Equal([Launch, done], disk.Processes);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "The relay sender outbox requires Windows DPAPI."; } }
    }
}
