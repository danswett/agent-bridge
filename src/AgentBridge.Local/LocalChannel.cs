using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Local;

// One connection on the local pipe, from either end: requests, responses and events framed
// as in docs/protocol/local-pipe.md, with the semantics of a SecureChannel (ordered sends
// under one lock, seq per channel, any number of requests outstanding, a bounded event
// buffer that drops the oldest). The host's end serves requests through a handler, exactly
// as ChannelHub does for the relay; the app's end sends them.
public sealed class LocalChannel : IClientChannel
{
    readonly Stream stream;
    readonly SemaphoreSlim sendLock = new(1, 1);
    readonly ConcurrentDictionary<long, TaskCompletionSource<(JsonElement, long)>> pending = new();
    readonly ConcurrentDictionary<long, Action<JsonElement>> listeners = new();
    readonly Channel<ChannelEvent> events;
    readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly CancellationTokenSource stop = new();
    readonly Func<IProtocolChannel, string, JsonElement, Task<object?>>? handler;
    readonly JsonSerializerOptions json;
    Exception? closeReason;
    long nextRequest;
    long lastEventSeq;
    // The seq of the last event read, kept by the read loop alone: each response is stamped with it.
    long lastReceivedSeq = -1;
    Task reader = Task.CompletedTask;

    public string PeerId { get; }
    public string PeerName { get; }
    public string PeerKind { get; }
    // The process on the other end and its ancestors, as the server found them when it
    // accepted the connection. Null on a client's own end.
    public PipePeer? Peer { get; internal set; }
    public bool IsOpen => !closed.Task.IsCompleted;
    public Task Closed => closed.Task;
    public Exception? CloseReason => closeReason;
    // Where a reply that could not be sent is said (the server's log); null on a client's own end.
    internal Action<string>? Log { get; set; }
    internal TimeProvider Time { get; set; } = TimeProvider.System;
    public ChannelReader<ChannelEvent> Events => events.Reader;

    internal LocalChannel(Stream stream, string peerId, string peerName, string peerKind,
        Func<IProtocolChannel, string, JsonElement, Task<object?>>? handler, JsonSerializerOptions? json = null, int eventCapacity = 1024)
    {
        this.stream = stream;
        this.handler = handler;
        this.json = json ?? ProtocolJson.Options;
        PeerId = peerId;
        PeerName = peerName;
        PeerKind = peerKind;
        events = Channel.CreateBounded<ChannelEvent>(new BoundedChannelOptions(Math.Max(1, eventCapacity))
        {
            SingleReader = false,
            SingleWriter = true,
            FullMode = BoundedChannelFullMode.DropOldest,
        });
    }

    internal void Start() => reader = Task.Run(ReadLoopAsync);

    public async Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
        (await RequestOrderedAsync(op, data, timeout, ct, progress)).Response;

    public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
    {
        ThrowIfClosed();
        var watch = op == LaunchWatch.Op && timeout is null
            ? LaunchWatch.Read(JsonSerializer.SerializeToElement(data, json)).Deadline : (DateTimeOffset?)null;
        var id = Interlocked.Increment(ref nextRequest);
        var tcs = new TaskCompletionSource<(JsonElement, long)>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        if (progress is not null) { listeners[id] = progress; }
        try
        {
            ThrowIfClosed();
            try { await SendAsync(Serialize(new { id, op, data }), ct); }
            // A host that answers and hangs up at once (Stop does) can have the client read the answer and the end of the stream, and close its
            // stream, while its own write is still completing: that write then fails though the host served the request and its answer is in.
            // The answer is the outcome; a failure with no answer in is the call's own, as ever.
            catch (Exception e) when (e is IOException or ObjectDisposedException && tcs.Task.IsCompletedSuccessfully) { }
            if (watch is { } deadline)
            {
                var now = Time.GetUtcNow();
                if (deadline < now) { deadline = now; }
                return await LaunchWatch.UntilAsync(tcs.Task, deadline > DateTimeOffset.MaxValue - LaunchWatch.ReplyMargin
                    ? DateTimeOffset.MaxValue : deadline + LaunchWatch.ReplyMargin, Time, ct);
            }
            return await tcs.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15), Time, ct);
        }
        finally
        {
            pending.TryRemove(id, out _);
            listeners.TryRemove(id, out _);
        }
    }

    public async Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        await sendLock.WaitAsync(ct);
        try
        {
            var seq = lastEventSeq + 1;
            await SendLockedAsync(Serialize(new { ev = name, seq, data }), ct);
            lastEventSeq = seq;
            return seq;
        }
        finally { sendLock.Release(); }
    }

    byte[] Serialize(object message) => JsonSerializer.SerializeToUtf8Bytes(message, json);

    // Tests: as if events had been dropped on the way, so the next one arrives after a gap.
    // Under the send lock: an event being sent meanwhile stored its own seq when done and wrote
    // over a skip made in between, so the gap a test made sometimes never happened.
    internal void SkipEventSeq(long count)
    {
        sendLock.Wait();
        try { lastEventSeq += count; }
        finally { sendLock.Release(); }
    }

    // Internal for tests that send a frame by hand.
    internal async Task SendAsync(byte[] plain, CancellationToken ct)
    {
        await sendLock.WaitAsync(ct);
        try { await SendLockedAsync(plain, ct); }
        finally { sendLock.Release(); }
    }

    async Task SendLockedAsync(byte[] plain, CancellationToken ct)
    {
        // Checked before writing, so a refused message leaves the connection usable, as a
        // SecureChannel's does.
        if (plain.Length > Frames.MaxMessageBytes) { throw new MessageTooLargeException(plain.Length); }
        ThrowIfClosed();
        try { await Frames.WriteAsync(stream, plain, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var gone = new IOException("the pipe could not send", e);
            Fail(gone);
            throw gone;
        }
    }

    void ThrowIfClosed()
    {
        if (closed.Task.IsCompleted) { throw new IOException("the pipe is closed", closeReason); }
    }

    async Task ReadLoopAsync()
    {
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var frame = await Frames.ReadAsync(stream, stop.Token);
                if (frame is null) { Fail(new IOException("the peer closed the pipe")); return; }
                var message = JsonDocument.Parse(frame).RootElement;
                if (message.ValueKind != JsonValueKind.Object) { throw new JsonException("a message that is not an object"); }
                // A response has re, an event ev, a request op; anything else is from a newer
                // peer and is ignored, as on the relay.
                if (message.TryGetProperty("re", out var re))
                {
                    // Progress is never the response (SecureChannel.Complete).
                    if (message.TryGetProperty("progress", out var progress)) { SecureChannel.Report(listeners, re.GetInt64(), progress); }
                    else
                    {
                        // As SecureChannel.Complete: the listener goes before the call is answered.
                        listeners.TryRemove(re.GetInt64(), out _);
                        if (pending.TryRemove(re.GetInt64(), out var tcs)) { tcs.TrySetResult((message.Clone(), lastReceivedSeq)); }
                    }
                }
                else if (message.TryGetProperty("ev", out var ev))
                {
                    var name = ev.GetString() ?? throw new JsonException("an event without a name");
                    var seq = message.GetProperty("seq").GetInt64();
                    var data = message.TryGetProperty("data", out var d) ? d.Clone() : default;
                    lastReceivedSeq = seq;
                    events.Writer.TryWrite(new ChannelEvent(name, seq, data));
                }
                else if (message.TryGetProperty("op", out var op) && handler is not null)
                {
                    _ = ServeAsync(message.GetProperty("id").GetInt64(), op.GetString() ?? "", message.TryGetProperty("data", out var d) ? d.Clone() : default);
                }
            }
        }
        catch (OperationCanceledException) { Fail(new IOException("the pipe was closed")); }
        // A frame that cannot be read leaves nothing to resynchronize on: the connection is over.
        catch (Exception e) { Fail(e); }
    }

    async Task ServeAsync(long id, string op, JsonElement data)
    {
        byte[] reply;
        Func<IProtocolChannel, Task>? then = null;
        var runsIfUnsent = false;
        var served = new ServedRequest(id, Serialize, b => SendAsync(b, default));
        ServedRequest.Enter(served);
        try
        {
            var result = await handler!(this, op, data);
            if (result is ChannelReply r) { (result, then, runsIfUnsent) = (r.Result, r.Then, r.RunsIfUnsent); }
            reply = Serialize(result is null ? new { re = id, ok = false, error = $"unknown op {op}" } : new { re = id, ok = true, result });
            if (reply.Length > Frames.MaxMessageBytes)
            {
                reply = Serialize(new { re = id, ok = false, error = $"response too large ({reply.Length} bytes)" });
                then = null;
            }
        }
        catch (Exception e)
        {
            // #9044: a refusal naming sessions in a turn carries their ids beside the error; an older app reads only error.
            reply = e is SessionsInTurnException { InTurn.Count: > 0 } named
                ? Serialize(new { re = id, ok = false, error = e.Message, inTurn = named.InTurn })
                : Serialize(new { re = id, ok = false, error = e.Message });
            then = null;
        }
        ServedRequest.Enter(null);
        // As on a relay channel (ChannelHub.ServeAsync): progress first, then the response.
        await served.CloseAsync();
        var sent = false;
        try
        {
            await SendAsync(reply, default);
            sent = true;
        }
        catch (Exception e) when (e is IOException or MessageTooLargeException or ObjectDisposedException)
        {
            // The client did not get its answer (it hung up first, or its pipe broke). What it asked for was accepted, though: an action (a Stop, a
            // Restart, a Leave) still runs, and the failure is said (#4134). Any other follow-up needs its response on the wire first.
            Log?.Invoke($"local pipe: the reply to {op} could not be sent ({e.GetType().Name}); {(then is not null && runsIfUnsent ? "its action runs anyway" : "nothing follows it")}");
            if (!runsIfUnsent) { then = null; }
        }
        finally { served.Responded(sent); }
        if (then is null) { return; }
        try { await then(this); }
        catch (Exception) { }
    }

    internal void Fail(Exception e)
    {
        Interlocked.CompareExchange(ref closeReason, e, null);
        if (!closed.TrySetResult()) { return; }
        events.Writer.TryComplete();
        foreach (var p in pending.Values) { p.TrySetException(new IOException("the pipe closed", e)); }
        stop.Cancel();
        try { stream.Dispose(); } catch (Exception) { }
    }

    public async ValueTask DisposeAsync()
    {
        Fail(new IOException("the pipe was closed by this end"));
        try { await reader; } catch (Exception) { }
    }
}

// #9044: a refusal naming the sessions in a turn; the error response carries them as inTurn beside its error (local-pipe.md, Messages).
public class SessionsInTurnException(string reason, IReadOnlyList<string> inTurn) : InvalidOperationException(reason)
{
    public IReadOnlyList<string> InTurn { get; } = inTurn;
}
