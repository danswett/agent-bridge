using AgentBridge.Host.Delivery.AgentReplies;

namespace AgentBridge.Host.Lite;

// Watches a held busy-Claude send for the prompt Claude takes, up to the 120 s watch, then reports watchEnded and stops
// (docs/message-delivery.md "Busy sends to Claude", #3856). The item stays held after the report: a prompt taken later is still found when
// the slot is next checked (D2b-2b1). A record freed or settled elsewhere ends the watch without being touched.
public sealed class BusyQueueWatcher(BusyQueueStore store, TimeProvider time)
{
    public static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    // Whether Claude took the prompt: transcript path, offset, request id. The real reader unless a test supplies one.
    public Func<string, long, string, bool> Taken { get; init; } = ClaudeQueue.Taken;

    // Tests only (#9714): raised once each pass is waiting on the clock, and once the watch ends, so a test steps the clock only
    // after the watcher is ready for it. Unset in the host, where nothing changes.
    internal Action? Paused { get; init; }

    // Starts the watch in the background. A watcher that fails leaves the record held, exactly as it was.
    public Task Start(string request, string? principal = null) => Task.Run(async () =>
    {
        try { await WatchAsync(request, default, principal); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    });

    public async Task WatchAsync(string request, CancellationToken ct = default, string? principal = null)
    {
        try { await PassesAsync(request, ct, principal); }
        finally { Paused?.Invoke(); }
    }

    async Task PassesAsync(string request, CancellationToken ct, string? principal)
    {
        if (store.Get(request, principal) is not { Held: true } first) { return; }
        // A queued send is watched until its Accepted time plus the watch; one that was unconfirmed with no row, for the watch from now.
        var until = first.Until ?? time.GetUtcNow() + BusyQueueStore.Watch;
        var (transcript, offset) = store.Tracking(request, principal);
        while (!ct.IsCancellationRequested)
        {
            var now = store.Get(request, principal);
            if (now is null || !now.Held || now.State == BusyQueueStore.Delivered) { return; }
            if (transcript is not null && Read(transcript, offset, request)) { store.SettleIf(request, r => r.Held && r.State != BusyQueueStore.Delivered, BusyQueueStore.Delivered, null, held: false, principal: principal); return; }
            if (time.GetUtcNow() >= until)
            {
                // An unconfirmed noRow send keeps its reason; a queued one is now reported watchEnded. Either stays held.
                if (now.State == BusyQueueStore.Queued) { store.SettleIf(request, r => r.Held && r.State == BusyQueueStore.Queued, BusyQueueStore.Unconfirmed, "watchEnded", held: true, principal: principal); }
                return;
            }
            try
            {
                // The wait is on the clock before it is said to be, so a step taken at once is not missed.
                var wait = Task.Delay(Poll, time, ct);
                Paused?.Invoke();
                await wait;
            }
            catch (OperationCanceledException) { return; }
        }
    }

    bool Read(string path, long from, string request)
    {
        try { return Taken(path, from, request); }
        catch (Exception e) when (e is not OutOfMemoryException) { return false; }
    }
}