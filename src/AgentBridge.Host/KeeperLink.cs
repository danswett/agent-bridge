using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Local;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// Keeper reconnect (DARK: only a headless keeper runs it, and none runs until agents.headless.copilot is on): the keeper's one link to its
// host. Calls go over the current connection, and its events are pumped into the one stream the keeper serves (KeeperServe). When the
// host's connection closes (a host restart), the keeper keeps draining on its timer and connects again with backoff: hello, keeper.register
// with the same request, nonce and version (the host acks a replay from the process its launch row holds, after a restart too), then,
// once its session was named, keeper.session again (the same keeper naming the same session is acked again). The host then records the new
// connection (KeeperChannels.Registered), so its end and wakes reach the keeper again. A refusal of either is final and ends the keeper as
// the host's end would (keeper.end into the stream): a released session was ended by its person, and a host refusing this keeper's version
// no longer controls it, so it must not run on unreachable.
internal sealed class KeeperLink(Func<CancellationToken, Task<IClientChannel>> connect, Func<IClientChannel, CancellationToken, Task<string?>> register,
    Action<string> log, TimeProvider? time = null)
{
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LongestRetry { get; init; } = TimeSpan.FromSeconds(30);

    readonly Channel<string> events = Channel.CreateUnbounded<string>();
    readonly TimeProvider clock = time ?? TimeProvider.System;
    IClientChannel? current;
    Func<IClientChannel, CancellationToken, Task<string?>>? rename;

    public ChannelReader<string> Events => events.Reader;
    // Wakes the keeper raises itself (its runtime's progress, #7218 F1), beside the host's.
    public ChannelWriter<string> Wakes => events.Writer;

    public IClientChannel Current => Volatile.Read(ref current) ?? throw new InvalidOperationException("the keeper has no connection to its host");

    // The first connection; the keeper registers over it itself (KeeperMain), so this one is not registered here.
    public async Task<IClientChannel> ConnectAsync(CancellationToken ct)
    {
        var channel = await connect(ct);
        Volatile.Write(ref current, channel);
        return channel;
    }

    // The session is named: each reconnect names it again with this, after registering.
    public void Named(Func<IClientChannel, CancellationToken, Task<string?>> again) => Volatile.Write(ref rename, again);

    // Until ct ends: the current connection's events into Events, and a new connection each time one closes.
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Pump(Current, ct);
                if (ct.IsCancellationRequested) { return; }
                log("keeper: the host's connection closed; reconnecting");
                if (!await ReconnectAsync(ct)) { await events.Writer.WriteAsync(AgentBridge.Inbox.Keeper.KeeperServe.End, ct); return; }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            events.Writer.TryComplete();
            if (Volatile.Read(ref current) is { } last) { await Quietly(last); }
        }
    }

    async Task Pump(IClientChannel channel, CancellationToken ct)
    {
        try { await foreach (var e in channel.Events.ReadAllAsync(ct)) { await events.Writer.WriteAsync(e.Name, ct); } }
        catch (Exception e) when (e is IOException or ObjectDisposedException or ChannelClosedException) { }
    }

    // True once registered (and renamed) over a new connection; false when the host refused the keeper again.
    async Task<bool> ReconnectAsync(CancellationToken ct)
    {
        var wait = FirstRetry;
        while (true)
        {
            await Task.Delay(wait, clock, ct);
            IClientChannel? channel = null;
            try
            {
                channel = await connect(ct);
                if (await register(channel, ct) is { } refused)
                {
                    log($"keeper: the host refused the keeper's registration again ({refused}); the keeper ends");
                    await Quietly(channel);
                    return false;
                }
                if (Volatile.Read(ref rename) is { } again && await again(channel, ct) is { } unnamed)
                {
                    log($"keeper: the host refused the keeper's session again ({unnamed}); the keeper ends");
                    await Quietly(channel);
                    return false;
                }
                if (Interlocked.Exchange(ref current, channel) is { } old) { await Quietly(old); }
                log("keeper: reconnected to the host");
                return true;
            }
            catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
                or InvalidOperationException or UnauthorizedAccessException || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                log($"keeper: no connection to the host yet ({e.GetType().Name}); retrying in {wait.TotalSeconds:0.#} s");
                if (channel is not null) { await Quietly(channel); }
                wait = wait * 2 < LongestRetry ? wait * 2 : LongestRetry;
            }
        }
    }

    static async Task Quietly(IClientChannel channel)
    {
        try { await channel.DisposeAsync(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
