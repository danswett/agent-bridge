using System.Collections.Concurrent;
using AgentBridge.Inbox.Keeper;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// L4 of headless launch (inbox-contract §6; MESSAGING's stop seam StopOptions.InboxEnd): how the host reaches a session's keeper. The keeper is
// always the pipe client (Eng's L5 ruling); its connection is recorded when its registration is acked and forgotten when it closes, a reconnect
// replacing it. A session reaches its keeper through the launch whose keeper named it (InboxStore.LaunchOf). End sends keeper.end and wake sends
// keeper.wake; both answer false when no keeper is connected, so a stop then terminates as it would without one. INERT until composed (L3c-2).
public sealed class KeeperChannels(Func<string, Guid?> launchOf)
{
    readonly ConcurrentDictionary<Guid, IProtocolChannel> channels = new();

    public void Registered(Guid request, IProtocolChannel channel)
    {
        channels[request] = channel;
        _ = channel.Closed.ContinueWith(_ => channels.TryRemove(new(request, channel)), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    // StopOptions.InboxEnd: true once the keeper was asked to end its runtime.
    public Task<bool> EndAsync(string session, CancellationToken ct) => SendAsync(session, KeeperServe.End, ct);

    // The session has new work in the inbox; a hint (the keeper also drains on its timer).
    public Task<bool> WakeAsync(string session, CancellationToken ct) => SendAsync(session, KeeperServe.Wake, ct);

    // The launches whose keepers are connected now (an app update suspends these), and ending one by its launch.
    public IReadOnlyList<Guid> Connected() => [.. channels.Where(c => c.Value.IsOpen).Select(c => c.Key)];

    public Task<bool> EndAsync(Guid request, CancellationToken ct) => SendAsync(request, KeeperServe.End, ct);

    Task<bool> SendAsync(string session, string name, CancellationToken ct) =>
        launchOf(session) is { } request ? SendAsync(request, name, ct) : Task.FromResult(false);

    async Task<bool> SendAsync(Guid request, string name, CancellationToken ct)
    {
        if (!channels.TryGetValue(request, out var channel) || !channel.IsOpen) { return false; }
        // The connection can break between the open check and the send; that is the same as no keeper (the stop then terminates it).
        try { await channel.SendEventAsync(name, null, ct); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { return false; }
        return true;
    }
}
