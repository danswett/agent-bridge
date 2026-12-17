using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;

using AgentBridge.Protocol;

namespace AgentBridge.Transport;

// Why a relay message connection carries no traffic; None while it is bound and open.
internal enum RelayMessageClose { None, Disconnected, AuthenticationFailed, AccountMismatch, DeviceMismatch, Refused, Disposed }

internal sealed class RelayMessageClosedException(RelayMessageClose reason)
    : Exception($"relay message connection closed: {reason}")
{
    public RelayMessageClose Reason => reason;
}

// Uncertain and Late are kept as sent, for the strict reader to judge (S9, O3); dropping them would make a late delivery look refused.
internal sealed record RelayMessageResult(Guid Request, string? Host, string? State, string? Error, string? Reason,
    JsonElement? Uncertain = null, JsonElement? Late = null);
// AcceptedAt (unix seconds) is when the relay first accepted the put; O1 bounds the sender's envelope by it.
internal sealed record RelayMessageDelivery(Guid Request, string Session, string SenderHost, string Principal, byte[] Capsule, long AcceptedAt);

// One signed-in relay socket's message controls: RelayClient, or a fake in tests. Only message-*
// controls go through it; nothing here reaches the test-only raw send or Unhandled.
internal interface IRelayMessageSocket : IAsyncDisposable
{
    string AccountId { get; }
    string DeviceId { get; }
    Task Completion { get; }
    event Action<JsonElement>? MessageControl;
    Task SendMessageControlAsync(object control, CancellationToken ct);
}

// X0 of docs/design/relay-store-and-forward-slices.md (#5657): one authenticated relay connection
// carrying this device's sender traffic (message-put) and host traffic (message-subscribe,
// message-ack, message-deliver). It carries nothing until a socket has signed in as the expected
// account and device; a failed or mismatched sign-in leaves it closed with a typed reason. A
// reconnect starts unbound: waiting requests fail and a subscription must be made again. Inert: no
// production caller or capability advertisement yet.
internal sealed class RelayMessageConnection(string account, string device,
    Func<CancellationToken, Task<IRelayMessageSocket>> connect) : IAsyncDisposable
{
    internal const int MaxWaiting = 256, MaxName = 256;
    static readonly int MaxEncodedCapsule = 4 * ((DurableMessageCapsule.MaxBytes + 2) / 3);

    sealed class Binding(IRelayMessageSocket socket) { public IRelayMessageSocket Socket => socket; public Action<JsonElement>? Receive; }

    readonly string device = device.ToLowerInvariant();
    readonly object gate = new();
    readonly SemaphoreSlim connecting = new(1, 1);
    readonly Dictionary<(Guid, string), TaskCompletionSource<RelayMessageResult>> waiting = [];
    Binding? bound;
    RelayMessageClose closed = RelayMessageClose.Disconnected;

    public RelayMessageClose Closed { get { lock (gate) { return closed; } } }

    // Raised on the socket's receive loop for a delivery addressed to this device.
    public event Action<RelayMessageDelivery>? Delivered;

    public async Task<RelayMessageClose> ConnectAsync(CancellationToken ct = default)
    {
        // One attempt at a time, so a superseded socket is always dropped before another binds.
        await connecting.WaitAsync(ct);
        try { return await BindAsync(ct); }
        finally { connecting.Release(); }
    }

    async Task<RelayMessageClose> BindAsync(CancellationToken ct)
    {
        lock (gate) { if (closed == RelayMessageClose.Disposed) { return closed; } }
        await DropAsync(RelayMessageClose.Disconnected);
        IRelayMessageSocket socket;
        try { socket = await connect(ct); }
        catch (RelayRefusedException e)
        {
            return await DropAsync(e.Code is CloseCodes.AuthFailed or CloseCodes.ProofFailed
                ? RelayMessageClose.AuthenticationFailed : RelayMessageClose.Refused);
        }
        // RelayClient's sign-in throws this when the relay assigns a different device id.
        catch (CryptographicException) { return await DropAsync(RelayMessageClose.DeviceMismatch); }
        var mismatch = !string.Equals(socket.AccountId, account, StringComparison.Ordinal) ? RelayMessageClose.AccountMismatch
            : !string.Equals(socket.DeviceId, device, StringComparison.OrdinalIgnoreCase) ? RelayMessageClose.DeviceMismatch
            : RelayMessageClose.None;
        var binding = new Binding(socket);
        binding.Receive = frame => Receive(binding, frame);
        // Listen before the binding is visible, so no reply to an early request is missed.
        socket.MessageControl += binding.Receive;
        lock (gate)
        {
            if (closed == RelayMessageClose.Disposed) { mismatch = RelayMessageClose.Disposed; }
            else if (mismatch == RelayMessageClose.None) { bound = binding; }
            closed = mismatch;
        }
        if (mismatch != RelayMessageClose.None)
        {
            socket.MessageControl -= binding.Receive;
            await socket.DisposeAsync();
            return mismatch;
        }
        _ = socket.Completion.ContinueWith(_ => DropAsync(RelayMessageClose.Disconnected, binding), TaskScheduler.Default);
        return RelayMessageClose.None;
    }

    // roleId and epoch (#6866, roleSendV1): a role-addressed put the relay admits through its seat store before queuing it. Send them
    // only to a relay that offers roleSendV1; without them the frame is exactly the unaddressed put.
    public Task<RelayMessageResult> PutAsync(Guid request, string host, string session, string principal, byte[] capsule, CancellationToken ct = default,
        string? roleId = null, int epoch = 0, string? holder = null)
    {
        if (roleId is not null && (!Guid.TryParseExact(roleId, "D", out _) || epoch < 1 || FleetSessionId.ForNode(holder, session) is null))
        { throw new ArgumentException("a role put needs a role id, an epoch from 1 and the full session id of its node"); }
        if (request == Guid.Empty || !Wire.IsDeviceId(host)) { throw new ArgumentException("not a request to a device id"); }
        if (!Named(session) || !Named(principal)) { throw new ArgumentException("no session or principal, or too long"); }
        if (capsule.Length > DurableMessageCapsule.MaxBytes) { throw new ArgumentException("capsule too large", nameof(capsule)); }
        host = host.ToLowerInvariant();
        var encoded = Convert.ToBase64String(capsule);
        return RequestAsync(request, host, roleId is null ? new { t = "message-put", request, host, session, principal, capsule = encoded }
            : new { t = "message-put", request, host, session, principal, capsule = encoded, roleId, epoch, holder }, ct);
    }

    // The relay answers a subscribe with no request id or host.
    public Task<RelayMessageResult> SubscribeAsync(CancellationToken ct = default) =>
        RequestAsync(Guid.Empty, "", new { t = "message-subscribe" }, ct);

    public Task<RelayMessageResult> AckAsync(Guid request, string session, CancellationToken ct = default)
    {
        if (request == Guid.Empty || !Named(session)) { throw new ArgumentException("no request or session, or too long"); }
        return RequestAsync(request, device, new { t = "message-ack", request, host = device, session }, ct);
    }

    // S9: this host's session outcome for a request in its own mailbox (O3); the relay answers with the stored state.
    public Task<RelayMessageResult> OutcomeAsync(Guid request, string session, string outcome, string? reason, CancellationToken ct = default)
    {
        if (request == Guid.Empty || !Named(session)) { throw new ArgumentException("no request or session, or too long"); }
        return RequestAsync(request, device, new { t = "message-outcome", request, host = device, session, outcome, reason }, ct);
    }

    // S10: the original sender's receipt for a request this host put to host, asked for one of its own agents. Keyed apart from the
    // request's own put, so neither answer completes the other.
    public Task<RelayMessageResult> ReceiptAsync(Guid request, string host, string principal, CancellationToken ct = default)
    {
        if (request == Guid.Empty || !Wire.IsDeviceId(host) || !Named(principal)) { throw new ArgumentException("no request, host or principal, or too long"); }
        return RequestAsync(request, Receipt + host.ToLowerInvariant(), new { t = "message-receipt", request, host = host.ToLowerInvariant(), principal }, ct);
    }

    const string Receipt = "receipt:";

    async Task<RelayMessageResult> RequestAsync(Guid request, string host, object control, CancellationToken ct)
    {
        var key = (request, host);
        var done = new TaskCompletionSource<RelayMessageResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        Binding binding;
        lock (gate)
        {
            binding = bound ?? throw new RelayMessageClosedException(closed);
            if (waiting.Count >= MaxWaiting) { throw new InvalidOperationException("too many relay message requests waiting"); }
            if (!waiting.TryAdd(key, done)) { throw new InvalidOperationException("that relay message request is already waiting"); }
        }
        try
        {
            // Closure is watched alongside the send, so a send failed or stuck on a lost or disposed socket fails with its typed reason; caller cancellation still throws.
            try
            {
                var send = binding.Socket.SendMessageControlAsync(control, ct); _ = send.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                await await Task.WhenAny(send, done.Task);
            }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException || e is OperationCanceledException && !ct.IsCancellationRequested)
            { await DropAsync(RelayMessageClose.Disconnected, binding); }
            return await done.Task.WaitAsync(ct);
        }
        finally
        {
            lock (gate) { if (waiting.TryGetValue(key, out var w) && w == done) { waiting.Remove(key); } }
        }
    }

    void Receive(Binding binding, JsonElement frame)
    {
        var type = Text(frame, "t");
        if (type is "message-result" or "message-receipt-result")
        {
            var request = Guid.TryParse(Text(frame, "request"), out var r) ? r : Guid.Empty;
            var host = Text(frame, "host");
            var key = type == "message-result" ? host ?? "" : Receipt + host;
            TaskCompletionSource<RelayMessageResult>? done;
            lock (gate) { if (bound != binding || !waiting.Remove((request, key), out done)) { return; } }
            done.TrySetResult(new(request, host, Text(frame, "state"), Text(frame, "error"), Text(frame, "reason"),
                frame.TryGetProperty("uncertain", out var uncertain) ? uncertain.Clone() : null,
                frame.TryGetProperty("late", out var late) ? late.Clone() : null));
        }
        else if (type == "message-deliver" && Delivery(frame) is { } delivery)
        {
            lock (gate) { if (bound != binding) { return; } }
            // One delivery the handler cannot cope with must not end the socket's receive loop.
            try { Delivered?.Invoke(delivery); }
            catch (Exception) { }
        }
    }

    RelayMessageDelivery? Delivery(JsonElement frame)
    {
        var capsule = Text(frame, "capsule");
        var buffer = new byte[DurableMessageCapsule.MaxBytes];
        if (!Guid.TryParse(Text(frame, "request"), out var request) || request == Guid.Empty
            || !string.Equals(Text(frame, "host"), device, StringComparison.OrdinalIgnoreCase)
            || Text(frame, "session") is not { } session || !Named(session) || Text(frame, "principal") is not { } principal || !Named(principal)
            || Text(frame, "senderHost") is not { } sender || !Wire.IsDeviceId(sender)
            || capsule is null || capsule.Length > MaxEncodedCapsule || !Convert.TryFromBase64String(capsule, buffer, out var length)
            || !frame.TryGetProperty("acceptedAt", out var a) || a.ValueKind != JsonValueKind.Number || !a.TryGetInt64(out var acceptedAt) || acceptedAt <= 0)
        { return null; }
        return new(request, session, sender.ToLowerInvariant(), principal, buffer[..length], acceptedAt);
    }

    // Unbinds the socket (only `only`, when given), fails every waiting request and closes it.
    async Task<RelayMessageClose> DropAsync(RelayMessageClose reason, Binding? only = null)
    {
        Binding? binding;
        TaskCompletionSource<RelayMessageResult>[] failed;
        lock (gate)
        {
            if (only is not null && bound != only) { return closed; }
            binding = bound;
            bound = null;
            // Disposal is final: a sign-in or socket failing after it still reports Disposed.
            reason = closed = closed == RelayMessageClose.Disposed ? closed : reason;
            failed = [.. waiting.Values];
            waiting.Clear();
        }
        if (binding is not null)
        {
            binding.Socket.MessageControl -= binding.Receive;
            try { await binding.Socket.DisposeAsync(); }
            catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException) { }
        }
        foreach (var w in failed) { w.TrySetException(new RelayMessageClosedException(reason)); }
        return reason;
    }

    public async ValueTask DisposeAsync() => await DropAsync(RelayMessageClose.Disposed);

    static string? Text(JsonElement frame, string name) =>
        frame.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    // The relay's ingress bound, which also keeps every control well inside Wire.MaxFrame.
    static bool Named(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= MaxName;
}
