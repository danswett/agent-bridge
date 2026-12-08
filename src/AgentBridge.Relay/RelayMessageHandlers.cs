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
                var resolve = type == "message-put" && targets is not null;
                if (request == Guid.Empty || (!resolve && (host is null || string.IsNullOrWhiteSpace(session))))
                { throw new RelayQueueException("bad-request"); }
                if (type == "message-put")
                {
                    var capsule = Text(message, "capsule"); var principal = Text(message, "principal");
                    if (string.IsNullOrWhiteSpace(principal) || capsule is null ||
                        capsule.Length > 4 * ((RelayMessageQueue.MaxCapsuleBytes + 2) / 3))
                    { throw new RelayQueueException("bad-request"); }
                    // The resolver's session rule runs before the queue read, so a malformed session never reads storage.
                    if (resolve && (NotText(message, "host") || NotText(message, "account") || (target is not null && host is null) ||
                        !RelayMessageTargetResolver.IsSession(session)))
                    { throw new RelayQueueException("bad-request"); }
                    var offer = new RelayMessageQueue.Offer(request, peer.Device, principal,
                        session!, Convert.FromBase64String(capsule));
                    if (!resolve) { receipt = await queue.AcceptAsync(peer.Account, host!, offer, lifetime.Token); }
                    else
                    {
                        var requested = Text(message, "account");
                        // An identical retry returns its committed receipt (a host-less one keeps its first host) before
                        // the roster is read, so a moved, ended or unreadable session never refuses an accepted request.
                        if ((requested is null || requested == peer.Account) &&
                            await queue.BoundAsync(peer.Account, offer, lifetime.Token, target) is { } bound)
                        { (host, receipt) = bound; }
                        // Queue only the trusted roster's single match; failures never fall back to the named host.
                        else if (await targets!.ResolveAsync(peer.Account, requested, target, session, lifetime.Token)
                            is var resolution && resolution.Code is { } code) { throw new RelayQueueException(code); }
                        else if (target is null)
                        { host = resolution.Host!; (host, receipt) = await queue.AcceptHostlessAsync(peer.Account, host, offer, lifetime.Token); }
                        else { host = resolution.Host!; receipt = await queue.AcceptAsync(peer.Account, host, offer, lifetime.Token); }
                    }
                }
                else if (type == "message-ack")
                {
                    if (!string.Equals(host, peer.Device, StringComparison.OrdinalIgnoreCase))
                    { throw new RelayQueueException("not-target"); }
                    receipt = await queue.AcknowledgeAsync(peer.Account, peer.Device, request, session, lifetime.Token);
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
                        capsule = Convert.ToBase64String(offer.Capsule) }, send.Token).WaitAsync(send.Token);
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
