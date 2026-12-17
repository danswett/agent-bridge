using System.Net.WebSockets;
using System.Text.Json;

namespace AgentBridge.Relay;

// Implemented only by an authenticated relay socket adapter, never deserialized from controls.
public interface IRelayMessagePeer
{
    string Account { get; }
    string Device { get; }
    string Kind { get; }
    CancellationToken Disconnected { get; }
    Task<bool> ApprovedAsync(CancellationToken ct);
    Task SendAsync(object control, CancellationToken ct);
}

// Inert per-socket core: no startup registration, backend, capability advertisement or wire caller.
public sealed class RelayMessageHandlers(RelayMessageQueue queue, IRelayMessagePeer peer,
    ILogger<RelayMessageHandlers> log, TimeProvider? time = null, RelayMessageTargetResolver? targets = null)
{
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly SemaphoreSlim reconcile = new(1, 1);
    readonly Dictionary<Guid, (long At, int Seconds)> retries = [];
    volatile bool subscribed;

    public async Task HandleAsync(JsonElement message, CancellationToken ct = default)
    {
        Guid.TryParse(Text(message, "request"), out var request);
        var target = Text(message, "host");
        var host = target is not null && Wire.IsDeviceId(target) ? target.ToLowerInvariant() : null;
        RelayMessageQueue.Receipt? receipt = null;
        string? error = null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Disconnected);
        try
        {
            await RequireApprovalAsync(lifetime.Token);
            var type = Text(message, "t");
            if (type == "message-subscribe")
            {
                subscribed = true;
                await ReconcileAsync(lifetime.Token);
            }
            else
            {
                var session = Text(message, "session");
                // A resolver resolves only named-host puts for now: a host-less put stays bad-request until its
                // one-first-host binding across retries lands, so it can never be queued on two hosts.
                if (request == Guid.Empty || host is null || string.IsNullOrWhiteSpace(session))
                { throw new RelayQueueException("bad-request"); }
                if (type == "message-put")
                {
                    var capsule = Text(message, "capsule"); var principal = Text(message, "principal");
                    if (string.IsNullOrWhiteSpace(principal) || capsule is null ||
                        capsule.Length > 4 * ((RelayMessageQueue.MaxCapsuleBytes + 2) / 3))
                    { throw new RelayQueueException("bad-request"); }
                    // The resolver's session rule runs before the queue read, so a malformed session never reads storage.
                    if (targets is not null && (NotText(message, "account") || !RelayMessageTargetResolver.IsSession(session)))
                    { throw new RelayQueueException("bad-request"); }
                    // A key-bound resolver needs the sender's exact pinned target key version; a malformed or
                    // omitted pin never reads storage, not even the retry-receipt lookup below.
                    long? keyVersion = targets is not null && message.TryGetProperty("keyVersion", out var pin)
                        ? pin.ValueKind == JsonValueKind.Number && pin.TryGetInt64(out var pinned) && pinned > 0
                            ? pinned : throw new RelayQueueException("bad-request")
                        : null;
                    if (keyVersion is null && targets is { RequiresKeyVersion: true })
                    { throw new RelayQueueException("bad-request"); }
                    var offer = new RelayMessageQueue.Offer(request, peer.Device, principal,
                        session, Convert.FromBase64String(capsule));
                    var requested = Text(message, "account");
                    if (targets is null) { receipt = await queue.AcceptAsync(peer.Account, host, offer, lifetime.Token); }
                    // An identical retry returns its committed receipt before the roster is read, so an ended or
                    // unreadable session never refuses an accepted request.
                    else if ((requested is null || requested == peer.Account) &&
                        await queue.BoundAsync(peer.Account, host, offer, lifetime.Token) is { } bound) { receipt = bound; }
                    // Queue only the trusted roster's match; failures never fall back to the named host.
                    else if (await targets.ResolveAsync(peer.Account, requested, host, session, keyVersion, lifetime.Token) is { Code: { } code })
                    { throw new RelayQueueException(code); }
                    else { receipt = await queue.AcceptAsync(peer.Account, host, offer, lifetime.Token); }
                }
                else if (type == "message-ack")
                {
                    if (!string.Equals(host, peer.Device, StringComparison.OrdinalIgnoreCase))
                    { throw new RelayQueueException("not-target"); }
                    receipt = await queue.AcknowledgeAsync(peer.Account, peer.Device, request, session, lifetime.Token);
                }
                // S9: the target host's session outcome for its own bound request (O3); a malformed outcome is bad-request.
                else if (type == "message-outcome")
                {
                    if (!string.Equals(host, peer.Device, StringComparison.OrdinalIgnoreCase))
                    { throw new RelayQueueException("not-target"); }
                    if (Text(message, "outcome") is not { } outcome) { throw new RelayQueueException("bad-request"); }
                    receipt = await queue.OutcomeAsync(peer.Account, peer.Device, request, session, outcome, Text(message, "reason"), lifetime.Token);
                }
                else { throw new RelayQueueException("bad-request"); }
            }
        }
        catch (RelayQueueException e) { error = e.Code; }
        catch (Exception e) when (e is ArgumentException or FormatException) { error = "bad-request"; }
        // An approval or store failure gets the put path's correlated reply; the result send below stays
        // outside, so a failed send is never answered twice, and disconnect still propagates.
        catch (Exception e) when (!lifetime.IsCancellationRequested &&
            e is IOException or TimeoutException or OperationCanceledException) { error = "unavailable"; }
        if (error is not null) { log.LogWarning("Relay message control refused: {Code}", error); }
        var result = new Dictionary<string, object?>
        {
            ["t"] = "message-result", ["host"] = host, ["request"] = request,
            ["state"] = receipt?.State, ["error"] = error
        };
        if (receipt?.Reason is { } reason) { result["reason"] = reason; }
        RelayMessageQueue.AddOutcome(result, receipt);
        await peer.SendAsync(result, lifetime.Token);
    }

    async Task RequireApprovalAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (peer.Kind != "host") { throw new RelayQueueException("not-approved"); }
        var approved = await peer.ApprovedAsync(ct).WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (!approved) { throw new RelayQueueException("not-approved"); }
    }

    public async Task ReconcileAsync(CancellationToken ct = default)
    {
        if (!subscribed || peer.Disconnected.IsCancellationRequested) { return; }
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Disconnected);
        await reconcile.WaitAsync(lifetime.Token);
        try
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
                using var approval = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timeout.Token);
                await RequireApprovalAsync(approval.Token);
            }
            catch (Exception e) when (e is IOException or TimeoutException ||
                e is OperationCanceledException && !lifetime.IsCancellationRequested)
            { log.LogWarning("Relay message approval check unavailable"); return; }
            var heads = await queue.PendingAsync(peer.Account, peer.Device, lifetime.Token);
            var live = heads.Select(d => d.Message.Request).ToHashSet();
            foreach (var id in retries.Keys.Where(id => !live.Contains(id)).ToArray()) { retries.Remove(id); }
            foreach (var delivery in heads)
            {
                var offer = delivery.Message;
                var prior = retries.GetValueOrDefault(offer.Request);
                if (prior.Seconds > 0 && clock.GetElapsedTime(prior.At) < TimeSpan.FromSeconds(prior.Seconds)) { continue; }
                retries[offer.Request] = (clock.GetTimestamp(), prior.Seconds == 0 ? 2 : Math.Min(30, prior.Seconds * 2));
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
                using var send = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, timeout.Token);
                try
                {
                    await RequireApprovalAsync(send.Token);
                    if (queue.IsExpired(delivery)) { continue; }
                    await peer.SendAsync(new { t = "message-deliver", request = offer.Request, host = peer.Device,
                        session = offer.Session, senderHost = offer.SenderHost, principal = offer.Principal,
                        capsule = Convert.ToBase64String(offer.Capsule), acceptedAt = delivery.AcceptedAt.ToUnixTimeSeconds() }, send.Token).WaitAsync(send.Token);
                }
                catch (Exception e) when (e is WebSocketException or IOException or TimeoutException ||
                    e is OperationCanceledException && !lifetime.IsCancellationRequested)
                { log.LogWarning("Relay message offer unconfirmed"); }
            }
        }
        catch (RelayQueueException e) { log.LogWarning("Relay message reconciliation refused: {Code}", e.Code); }
        finally { reconcile.Release(); }
    }

    // The future socket adapter owns this task and awaits it on disconnect; no fire-and-forget timer.
    public async Task RunAsync(CancellationToken ct = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Disconnected);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2), clock);
        try
        {
            while (await timer.WaitForNextTickAsync(lifetime.Token)) { await ReconcileAsync(lifetime.Token); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || peer.Disconnected.IsCancellationRequested) { }
    }

    static string? Text(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    static bool NotText(JsonElement message, string name) =>
        message.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null);
}
