namespace AgentBridge.Host.Lite;

// #6952 / §5a (docs/design/no-restart-update-architecture.md): resends the outbox's held items whose every attempt was proven never to
// have left this host (LiteSenderOutbox.Resendable), under the same request id, once their host is present again; the receiver dedups
// by request id and CustodialLiteLink settles or keeps the item exactly as for a first send. One item at a time; an item whose attempt
// may have left is never resent here (it keeps today's unconfirmed rule).
public sealed class LiteSenderResend(AgentLiteSender sender, Func<IEnumerable<LiteCustodyItem>> resendable, Action<string>? log = null, Action? reap = null)
{
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        sender.Observe();
        reap?.Invoke(); // #9847: archive aged items first, once the outbox nears full
        var sent = 0;
        foreach (var item in resendable())
        {
            ct.ThrowIfCancellationRequested();
            if (await sender.ResendAsync(item, ct).ConfigureAwait(false) is not { } outcome || outcome.Code == CustodialLiteLink.Stale) { continue; }
            sent++;
            log?.Invoke($"lite resend {item.Request:D} to {item.Peer}: {outcome.Kind}{(outcome.Code is { } code ? " (" + code + ")" : "")}");
        }
        return sent;
    }

    public async Task RunAsync(TimeSpan every, TimeProvider time, CancellationToken ct)
    {
        using var tick = new PeriodicTimer(every, time);
        try
        {
            while (await tick.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try { await RunOnceAsync(ct).ConfigureAwait(false); }
                catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { log?.Invoke($"lite resend: {e.GetType().Name}"); }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }
}
