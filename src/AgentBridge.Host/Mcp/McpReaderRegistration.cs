namespace AgentBridge.Host.Mcp;

// A cold lane is not a permanent refusal. Renew even acknowledged registrations so the host can rebind an incarnation.
internal sealed class McpReaderRegistration : IAsyncDisposable
{
    readonly IMcpCalls host;
    readonly string session;
    readonly Task closed;
    readonly TimeProvider time;
    readonly CancellationTokenSource stop = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly Task run;
    readonly object lifetime = new();
    Task? disposal;

    internal McpReaderRegistration(IMcpCalls host, string session, Task closed, bool registered, TimeProvider? time = null)
    {
        (this.host, this.session, this.closed, this.time) = (host, session, closed, time ?? TimeProvider.System);
        run = RunAsync(registered);
    }

    internal async Task<bool> RefreshAsync(CancellationToken ct = default)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
        try
        {
            await gate.WaitAsync(limit.Token);
            try { return await McpInbox.RegisterAsync(host, session, limit.Token); }
            finally { gate.Release(); }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && stop.IsCancellationRequested) { return false; }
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
