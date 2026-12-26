using System.Threading.Channels;
using AgentBridge.Transport;

namespace AgentBridge.Host.Mcp;

// A cold lane is not a permanent refusal. Against an older host, renew even acknowledged registrations so it can rebind an
// incarnation. A host that signals (#7699) is registered with once per connection, and again only when it sends inbox.register.
internal sealed class McpReaderRegistration : IAsyncDisposable
{
    readonly IMcpCalls host;
    readonly string session;
    readonly Task closed;
    readonly TimeProvider time;
    readonly ChannelReader<ChannelEvent>? signals;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly Task run;
    readonly object lifetime = new();
    Task? disposal;
    volatile bool registered;

    internal McpReaderRegistration(IMcpCalls host, string session, Task closed, bool registered, TimeProvider? time = null,
        ChannelReader<ChannelEvent>? signals = null)
    {
        (this.host, this.session, this.closed, this.time, this.signals, this.registered) = (host, session, closed, time ?? TimeProvider.System, signals, registered);
        run = signals is null ? RunAsync(registered) : ListenAsync();
    }

    internal bool Signalled => signals is not null;
    internal bool Registered => registered;

    internal async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        try
        {
            await gate.WaitAsync(limit.Token);
            try { return registered = await McpInbox.RegisterAsync(host, session, limit.Token); }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested) { return false; }
    }

    async Task ListenAsync()
    {
        try
        {
            while (true)
            {
                var ready = signals!.WaitToReadAsync(stop.Token).AsTask();
                if (await Task.WhenAny(ready, closed) == closed || !await ready) { return; }
                var asked = false;
                while (signals.TryRead(out var signal)) { asked |= signal.Name == InboxReadOps.Register; }
                if (asked) { await RefreshAsync(stop.Token); }
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Cancel(); }
    }

    async Task RunAsync(bool registered)
    {
        var seconds = registered ? 30 : 1;
        try
        {
            while (true)
            {
                if (await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(seconds), time, stop.Token), closed) == closed) { return; }
                stop.Token.ThrowIfCancellationRequested();
                registered = await RefreshAsync(stop.Token);
                seconds = registered ? 30 : Math.Min(seconds * 2, 30);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { stop.Cancel(); }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifetime) { return new(disposal ??= DisposeCoreAsync()); }
    }

    async Task DisposeCoreAsync()
    {
        stop.Cancel();
        await run;
        await gate.WaitAsync();
        gate.Release();
        stop.Dispose();
        gate.Dispose();
    }
}
