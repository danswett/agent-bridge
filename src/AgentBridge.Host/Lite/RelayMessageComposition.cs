using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// X2 (#5671, docs/design/relay-store-and-forward-slices.md): the host's relay message composition root. With
// relayMessages.enabled on it composes the sender's relay route (X2b), the receiving lane (S7, handed to the delivery
// lane through F1's LaneCompositionRelayHandoff) and the typed message connection (X0) on each relay socket, which
// subscribes once the lane is attached. Off, Create returns null and none of them, nor the outbox folder, exists.
// Advertises no capability: the key client and the outcome/lookup cuts remain open. O1: a delivery is offered only when its sealed
// lite envelope verifies against the sender host's pinned own-peer key (RelayMessageEvidence); otherwise it is refused unopened and
// stays queued at the relay: nothing is offered to the lane or acknowledged.
internal sealed class RelayMessageComposition : IAsyncDisposable
{
    const int MaxPending = RelayMessageConnection.MaxWaiting;

    internal sealed record Parts(string Folder, P256KeyPair Key, Func<string?> Account, ILiteMode Mode,
        Func<string, SessionProcess?> ProcessOf, Action<string> Log)
    {
        // No host client resolves a target's key record yet (S3/X3), so production refuses keyUnavailable.
        public Func<string, (byte[] PublicKey, long Version)> ResolveKey { get; init; } =
            _ => throw new InvalidOperationException("no relay message key client");
        // Null while lane delivery is off: a delivery is then refused and stays queued at the relay.
        public IRelayLaneHandoff? Handoff { get; init; }
        // O1: this account's pinned own-peer record, the only source of a sender host's signing key. Null trusts no sender.
        public ILitePeers? Peers { get; init; }
        public TimeProvider Time { get; init; } = TimeProvider.System;
        public CancellationToken Stopping { get; init; }
        // Whether the attached relay offers roleSendV1; the relay client's ready capabilities in production.
        public Func<IRelayMessageSocket, bool> RoleSendOffered { get; init; } = socket => socket is RelayClient client && client.Capabilities.Contains(RoleSendCapability);
        // S9b: the delivery lane's status for a request (LaneComposition.Status); null reports no session outcomes.
        public Func<Guid, string, DeliverySender, DeliveryOfferStatus?>? Status { get; init; }
    }

    readonly Parts parts;
    readonly string self;
    readonly RelayMessageOutbox outbox;
    readonly ConcurrentDictionary<Guid, RelayMessageDelivery> pending = new();
    readonly ConcurrentDictionary<Guid, (string Session, string Principal, string Account)> sessions = new();
    readonly RelayMessageOutcomeOutbox? outcomes;
    readonly CancellationTokenSource stopping;
    readonly Task reporting = Task.CompletedTask;
    RelayMessageConnection? connection;
    // Whether the bound relay offers roleSendV1 (RelayMessageIngress.RoleSendCapability): only then does a role put carry its seat, as an
    // older relay ignores the members and would queue the put unadmitted. Kept per connection, so a put asks the socket of the very
    // connection it goes on, never one a reconnect has since replaced.
    internal const string RoleSendCapability = "roleSendV1";
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<RelayMessageConnection, Func<bool>> roleSend = new();

    internal RelayMessageSender Sender { get; }
    internal RelayMessageLane Lane { get; }

    RelayMessageComposition(Parts parts)
    {
        this.parts = parts;
        self = Wire.DeviceId(parts.Key.Public);
        outbox = new RelayMessageOutbox(parts.Folder, parts.Log);
        var relay = new Adapter(this);
        Sender = new RelayMessageSender(outbox, parts.ResolveKey, relay, parts.Time);
        Lane = new RelayMessageLane(relay, new Releasing(this, parts.Handoff ?? new NoLane()), relay, parts.Log);
        stopping = CancellationTokenSource.CreateLinkedTokenSource(parts.Stopping);
        if (parts.Status is not null)
        {
            outcomes = new RelayMessageOutcomeOutbox(parts.Folder, parts.Log);
            reporting = ReportEveryAsync(TimeSpan.FromSeconds(5));
        }
    }

    // S9b: a pass reports what the lane has settled for each acknowledged request; it only reads the journal, never re-types.
    // A pass uses one bound connection throughout and reports only the records of that connection's account.
    internal Task<int> ReportOutcomesAsync(CancellationToken ct) => outcomes is null || Volatile.Read(ref connection) is not { } bound
        ? Task.FromResult(0)
        : outcomes.TickAsync(bound.Account, parts.Status!, async (request, session, outcome, reason, token) =>
        {
            var result = await bound.OutcomeAsync(request, session, outcome, reason, token);
            return (result.State, result.Error);
        }, ct);

    async Task ReportEveryAsync(TimeSpan every)
    {
        try
        {
            using var timer = new PeriodicTimer(every, parts.Time);
            while (await timer.WaitForNextTickAsync(stopping.Token))
            {
                // Any error fails only this pass; the next tick tries again. Only stopping ends the loop.
                try { await ReportOutcomesAsync(stopping.Token); }
                catch (Exception e) when (e is not OperationCanceledException || !stopping.IsCancellationRequested) { parts.Log($"relay messages: outcome pass failed ({e.GetType().Name})"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    // Read once at start, like the other start-time settings: off composes nothing.
    public static RelayMessageComposition? Create(HostSettings settings, Parts parts) =>
        settings.RelayMessages ? new RelayMessageComposition(parts) : null;

    // Off, exactly AgentLiteSender.ForHost; on, the same sender with the relay route set.
    public static AgentLiteSender LiteSender(RelayMessageComposition? relay, string folder, ILiteMode mode, ILiteLink link,
        AgentCredentials? credentials, byte[] staticPublic, LiteSenderOutbox? outbox = null, Func<AgentBridge.Host.Delivery.Staging.AttachmentStore?>? files = null,
        ILiteBlobs? blobs = null) => relay is null
        ? AgentLiteSender.ForHost(folder, mode, link, credentials, staticPublic, outbox, files, blobs)
        : new(mode, OperatingSystem.IsWindows() ? new CustodialLiteLink(link, outbox ?? new LiteSenderOutbox(folder)) : link,
            c => credentials?.IsLive(c) == true, AgentLiteSender.HostSigner(folder, mode), staticPublic) { Relay = relay.Sender, Files = files, Blobs = blobs, Requests = link as IFleetLaunchLink, Probes = link };

    // Binds a fresh message connection to the relay loop's signed-in socket and subscribes. The relay loop owns the
    // socket: the connection borrows it and never closes it. A reconnect attaches again, which resubscribes.
    public async Task AttachAsync(IRelayMessageSocket socket, CancellationToken ct)
    {
        if (parts.Account() is not { } account) { return; }
        var next = new RelayMessageConnection(account, self, _ => Task.FromResult<IRelayMessageSocket>(new Borrowed(socket)));
        roleSend.AddOrUpdate(next, () => parts.RoleSendOffered(socket));
        next.Delivered += Received;
        if (Interlocked.Exchange(ref connection, next) is { } previous) { await previous.DisposeAsync(); }
        try
        {
            var closed = await next.ConnectAsync(ct);
            if (closed != RelayMessageClose.None) { parts.Log($"relay messages: not bound ({closed})"); return; }
            var subscribed = await next.SubscribeAsync(ct);
            if (subscribed.Error is { } error) { parts.Log($"relay messages: subscribe refused ({error})"); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException)
        { parts.Log($"relay messages: attach failed ({e.GetType().Name})"); }
    }

    void Received(RelayMessageDelivery delivery)
    {
        if (pending.Count >= MaxPending) { return; } // the relay offers it again
        pending.TryAdd(delivery.Request, delivery);
        _ = Task.Run(PumpAsync);
    }

    // A tick that finds another running returns; the running pump ticks again while deliveries are waiting.
    async Task PumpAsync()
    {
        try { while (!pending.IsEmpty && (await Lane.TickAsync(parts.Stopping)).Ran) { } }
        catch (OperationCanceledException) { }
    }

    RelayMessageConnection Bound() => Volatile.Read(ref connection) ?? throw new RelayMessageClosedException(RelayMessageClose.Disconnected);

    // Opens a delivery with this host's device key against its exact routing; a capsule that does not open stays queued.
    RelayLaneMessage? Open(RelayMessageDelivery d)
    {
        var id = d.Request.ToString("D");
        if (parts.Account() is not { } account) { return null; }
        if (!d.Principal.StartsWith($"agent:{d.SenderHost}/", StringComparison.Ordinal))
        { parts.Log($"relay message {id}: principal is not of its sender host; left queued at the relay"); return null; }
        byte[] plain;
        try
        {
            plain = DurableMessageCapsule.Open(d.Capsule, new(account, d.SenderHost, d.Principal, self, d.Session,
                RelayMessageSender.AnyInstance, d.Request), parts.Key);
        }
        catch (CapsuleException e) { parts.Log($"relay message {id}: capsule not opened ({e.Code}); left queued at the relay"); return null; }
        string? body, refusal;
        byte[]? signer;
        try { (body, refusal) = RelayMessageEvidence.Verify(plain, d, account, self, parts.Peers, out signer); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        if (body is null) { parts.Log($"relay message {id}: sender evidence not verified (O1: {refusal}); left queued at the relay"); return null; }
        var sender = new DeliverySender(d.Principal);
        var durable = parts.ProcessOf(d.Session) is { } process
            ? new DeliveryQueueItem(d.Request, d.Session, d.Session, sender, body, account, process, parts.Time.GetUtcNow()) : null;
        sessions[d.Request] = (d.Session, d.Principal, account);
        // Drain re-checks that the sender host is still pinned with the key this envelope verified against (revocation fails closed).
        return new(d.Request, d.Session, sender, body, () => parts.Mode.On && parts.Account() == account
            && RelayMessageEvidence.SenderPinned(parts.Peers, d.Principal, signer), Durable: durable);
    }

    public async ValueTask DisposeAsync()
    {
        stopping.Cancel();
        await reporting;
        stopping.Dispose();
        if (Interlocked.Exchange(ref connection, null) is { } bound) { await bound.DisposeAsync(); }
        outbox.Dispose();
    }

    // The put, pull and ACK sides of the bound connection.
    sealed class Adapter(RelayMessageComposition owner) : IRelayMessagePut, IRelayPullSource, IRelayAckSink
    {
        public async Task<RelayMessageReceipt> PutAsync(RelayOutboxMessage message, CancellationToken ct)
        {
            var b = message.Binding;
            // A role put whose relay does not offer roleSendV1 goes as today's put; the send was resolved and re-checked through the seat.
            var bound = owner.Bound();
            var seat = message.Seat is { } held && owner.roleSend.TryGetValue(bound, out var offered) && offered() ? held : null;
            var result = await bound.PutAsync(b.Request, b.TargetHost, b.TargetSession, b.SenderPrincipal, message.Capsule, ct, seat?.RoleId, seat?.Epoch ?? 0, seat?.Holder);
            // The relay's answer is read by the strict S1 parser against the bound operation, never trusted as is.
            var frame = new Dictionary<string, object?>
            { ["t"] = "message-result", ["host"] = result.Host, ["request"] = result.Request.ToString("D"), ["state"] = result.State };
            if (result.Error is not null) { frame["error"] = result.Error; }
            if (result.Reason is not null) { frame["reason"] = result.Reason; }
            if (result.Uncertain is { } uncertain) { frame["uncertain"] = uncertain; }
            if (result.Late is { } late) { frame["late"] = late; }
            return RelayMessages.Read(JsonSerializer.SerializeToUtf8Bytes(frame), new(b.Account, b.TargetHost, b.Request, b.TargetSession));
        }

        public Task<IReadOnlyList<RelayLaneMessage>> PullAsync(CancellationToken cancellation)
        {
            var opened = new List<RelayLaneMessage>();
            // Ticks run one at a time, so routing left by an earlier batch (canceled before its offer or ACK) is stale.
            owner.sessions.Clear();
            foreach (var request in owner.pending.Keys)
            {
                if (owner.pending.TryRemove(request, out var delivery) && owner.Open(delivery) is { } message) { opened.Add(message); }
            }
            return Task.FromResult<IReadOnlyList<RelayLaneMessage>>(opened);
        }

        public async Task AckAsync(Guid request, CancellationToken cancellation)
        {
            if (!owner.sessions.TryRemove(request, out var route)) { throw new InvalidOperationException("no session for that request"); }
            // S9b: the offer already tracked the outcome; this is a no-op then, and still guards an ack whose offer did not.
            // A failure to track throws before any ack is sent (the relay offers the request again); a refused ack's record ends on not-found.
            owner.outcomes?.Track(request, route.Session, route.Principal, route.Account);
            owner.outcomes?.Admit(request);
            var result = await owner.Bound().AckAsync(request, route.Session, cancellation);
            if (result.Error is { } error) { throw new InvalidOperationException($"ack refused: {error}"); }
        }
    }

    sealed class NoLane : IRelayLaneHandoff
    {
        public DeliveryOfferStatus Offer(RelayLaneMessage message) =>
            new(DeliveryOfferState.Refused, $"Target {message.Target}: lane delivery is off");
    }

    // An offer the lane does not hold durably is never acknowledged, so its routing is released now; a relay retry reopens it.
    sealed class Releasing(RelayMessageComposition owner, IRelayLaneHandoff inner) : IRelayLaneHandoff
    {
        public DeliveryOfferStatus Offer(RelayLaneMessage message)
        {
            DeliveryOfferStatus status;
            try
            {
                // The offer wakes dispatch, so the outcome is owed before it: a crash after the offer still reports. It stays
                // pending until the lane answers, and a refusal retracts it, so a request the host never held reports nothing.
                // A record for an offer that is never acked ends on the relay's not-found, as a refused ack's does.
                if (owner.sessions.TryGetValue(message.Request, out var route)) { owner.outcomes?.Track(message.Request, route.Session, route.Principal, route.Account, pending: true); }
                status = inner.Offer(message);
            }
            catch { owner.sessions.TryRemove(message.Request, out _); throw; }
            if (status.State is DeliveryOfferState.Queued or DeliveryOfferState.Delivered) { owner.outcomes?.Admit(message.Request); }
            else { owner.sessions.TryRemove(message.Request, out _); owner.outcomes?.Retract(message.Request); }
            return status;
        }
    }

    internal int RoutingHeld => sessions.Count;

    // The relay loop's socket, lent to the connection: disposing the connection never closes it.
    sealed class Borrowed(IRelayMessageSocket socket) : IRelayMessageSocket
    {
        public string AccountId => socket.AccountId;
        public string DeviceId => socket.DeviceId;
        public Task Completion => socket.Completion;
        public event Action<JsonElement>? MessageControl { add => socket.MessageControl += value; remove => socket.MessageControl -= value; }
        public Task SendMessageControlAsync(object control, CancellationToken ct) => socket.SendMessageControlAsync(control, ct);
        public ValueTask DisposeAsync() => default;
    }
}
