using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Relay;

// Attaches one authenticated relay connection to message custody. X1 supplies the RelayHub caller.
// The queue keeps no state outside the store and commits by CAS, so this second instance over the
// ingress store behaves like another replica's.
public sealed class RelayMessageSockets(RelayMessageIngress ingress, IRosterStore? store,
    ILoggerFactory logs, TimeProvider time, RelayMessageOptions? policy = null)
{
    readonly RelayMessageQueue? queue = store is null ? null :
        (policy ?? new()).Queue(store, logs.CreateLogger<RelayMessageQueue>(), time);

    public RelayMessageSocket Attach(IRelayMessagePeer peer)
    {
        ArgumentNullException.ThrowIfNull(peer);
        var handlers = queue is null ? null :
            new RelayMessageHandlers(queue, peer, logs.CreateLogger<RelayMessageHandlers>(), time);
        return new(ingress, peer, handlers, logs.CreateLogger<RelayMessageSocket>(), queue is null ? null : new(queue, peer, logs));
    }
}

// The worker starts at attach, before any subscribe, and disposal cancels and awaits it.
// Every put is admitted only by RelayMessageIngress; the handlers serve subscribe and ACK.
public sealed class RelayMessageSocket : IAsyncDisposable
{
    readonly RelayMessageIngress ingress;
    readonly IRelayMessagePeer peer;
    readonly RelayMessageHandlers? handlers;
    readonly RelayMessageLookup? lookup;
    readonly ILogger<RelayMessageSocket> log;
    readonly CancellationTokenSource stop;
    readonly Task worker;
    int disposed;

    internal RelayMessageSocket(RelayMessageIngress ingress, IRelayMessagePeer peer,
        RelayMessageHandlers? handlers, ILogger<RelayMessageSocket> log, RelayMessageLookup? lookup = null)
    {
        (this.ingress, this.peer, this.handlers, this.log, this.lookup) = (ingress, peer, handlers, log, lookup);
        stop = CancellationTokenSource.CreateLinkedTokenSource(peer.Disconnected);
        worker = handlers?.RunAsync(stop.Token) ?? Task.CompletedTask;
    }

    public async Task HandleAsync(ReadOnlyMemory<byte> frame, CancellationToken ct = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        // The hub's existing control bound, checked before parse so no oversize frame reaches custody.
        if (frame.Length > Wire.MaxFrame) { await RefuseAsync("frame-too-large", lifetime.Token); return; }
        JsonElement message;
        try { using var document = JsonDocument.Parse(frame); message = document.RootElement.Clone(); }
        catch (JsonException) { await RefuseAsync("bad-request", lifetime.Token); return; }
        var type = Text(message, "t");
        // Disabled messaging refuses before approval, so a pending approval cannot hang an unsupported put.
        if (handlers is null)
        {
            if (type == "message-put") { await PutRefusedAsync("unsupported", message, lifetime.Token); }
            else { await RefuseAsync("unsupported", lifetime.Token, message); }
            return;
        }
        if (type == "message-put")
        {
            bool host;
            try { host = peer.Kind == "host" && await peer.ApprovedAsync(lifetime.Token).WaitAsync(lifetime.Token); }
            catch (Exception e) when (!lifetime.IsCancellationRequested &&
                e is IOException or TimeoutException or OperationCanceledException)
            { await PutRefusedAsync("unavailable", message, lifetime.Token); return; }
            await peer.SendAsync(await ingress.HandleAsync(peer.Account, peer.Device, host, message, lifetime.Token),
                lifetime.Token);
        }
        else if (type is "message-subscribe" or "message-ack" or "message-outcome") { await handlers.HandleAsync(message, lifetime.Token); }
        // S10: the original sender's receipt lookup (RelayMessageLookup).
        else if (type == "message-receipt" && lookup is not null) { await lookup.HandleAsync(message, lifetime.Token); }
        else { await RefuseAsync("unsupported", lifetime.Token, message); }
    }

    // A parsed put refused here still leaves ingress's one typed record per put (#5641).
    Task PutRefusedAsync(string code, JsonElement message, CancellationToken ct) =>
        peer.SendAsync(ingress.Refuse(peer.Account, peer.Device, message, code), ct);

    // A parsed frame keeps its request and validated lowercase host, as ingress and the handlers do;
    // only a frame that never parsed is refused with empty correlation.
    Task RefuseAsync(string code, CancellationToken ct, JsonElement? message = null)
    {
        log.LogWarning("Relay message socket refused: {Code}", code);
        var request = message is { } m && Guid.TryParse(Text(m, "request"), out var id) ? id : Guid.Empty;
        var target = message is { } parsed ? Text(parsed, "host") : null;
        var host = target is not null && Wire.IsDeviceId(target) ? target.ToLowerInvariant() : null;
        return peer.SendAsync(new Dictionary<string, object?>
        {
            ["t"] = "message-result", ["host"] = host, ["request"] = request, ["state"] = null, ["error"] = code
        }, ct);
    }

    static string? Text(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) { return; }
        stop.Cancel();
        try { await worker; }
        catch (Exception e) when (e is not OperationCanceledException)
        { log.LogWarning("Relay message worker ended with {Error}", e.GetType().Name); }
        stop.Dispose();
    }
}
