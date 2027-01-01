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
// no longer controls it, so it must not run on unreachable. Except "unavailable": a host just restarted whose headless composition is not up
// yet says that of every keeper, so it is retried like no connection.
internal sealed class KeeperLink(Func<CancellationToken, Task<IClientChannel>> connect, Func<IClientChannel, CancellationToken, Task<string?>> register,
    Action<string> log, TimeProvider? time = null)
{
    public TimeSpan FirstRetry { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan LongestRetry { get; init; } = TimeSpan.FromSeconds(30);

    readonly Channel<string> events = Channel.CreateUnbounded<string>();
    readonly TimeProvider clock = time ?? TimeProvider.System;
    IClientChannel? current;
    Func<IClientChannel, CancellationToken, Task<string?>>? rename;
    volatile bool stopped;
    // Recording the session's name and installing a connection are one step under this, so no connection is installed unnamed once the
    // session is named, and no naming returns without the current connection named.
    readonly Lock gate = new();

    // The host's answer while its headless composition is not up (KeeperRegisterOp, KeeperSessionOp): not about this keeper.
    internal const string Unavailable = "unavailable";

    // keeper.attention (#7646 PR 2): sends the Error attention code the keeper raised (null clears it) over a named connection, returning a
    // refusal's reason. The latest code is sent over the current connection, and over each new one, so a host restart shows it again.
    public Func<IClientChannel, string?, CancellationToken, Task<string?>>? Raise { get; init; }
    string? raised;
    (IClientChannel? Channel, string? Code) sent;
    readonly SemaphoreSlim raising = new(1, 1);
    int retrying;
    // What the host holds after a send that failed or was refused: not known, so the next code, a clear too, is sent over that connection.
    const string Unknown = "";

    public ChannelReader<string> Events => events.Reader;
    // Wakes the keeper raises itself (its runtime's progress, #7218 F1), beside the host's.
    public ChannelWriter<string> Wakes => events.Writer;

    public IClientChannel Current => Volatile.Read(ref current) ?? throw new InvalidOperationException("the keeper has no connection to its host");

    // The first connection; the keeper registers over it itself (KeeperMain), so this one is not registered here.
    public async Task<IClientChannel> ConnectAsync(CancellationToken ct)
    {
        var channel = await connect(ct);
        lock (gate) { current = channel; }
        return channel;
    }

    // Names the session over the current connection; a connection lost meanwhile (the host restarting while ACP negotiated) is waited out
    // and the naming tried again over the next one. Once named, each reconnect names it again. A refusal is returned as it is.
    public async Task<string?> NameAsync(Func<IClientChannel, CancellationToken, Task<string?>> name, CancellationToken ct)
    {
        while (true)
        {
            var channel = Current;
            try
            {
                if (await name(channel, ct) is { } refused) { return refused; }
                // A reconnect that installed another connection before the name was recorded did not name it there: name it there too (the
                // host acks the same keeper naming the same session again).
                bool named;
                lock (gate)
                {
                    rename = name;
                    named = ReferenceEquals(current, channel);
                }
                if (!named) { continue; }
                _ = SendRaisedAsync(ct);
                return null;
            }
            // The host refusing the call itself is its answer, not a connection lost: waiting would wait on a connection still there. The
            // naming call (LocalClient.CallAsync) says so as HostErrorException; a pipe-level refusal as LocalRefusedException.
            catch (Exception refused) when (refused is AgentBridge.Local.LocalRefusedException or HostErrorException)
            { return refused.Message is { Length: > 0 } why ? why : "refused"; }
            catch (Exception e) when (e is IOException or ObjectDisposedException && !ct.IsCancellationRequested)
            {
                log($"keeper: the host's connection went while naming the session ({e.GetType().Name}); waiting for the next one");
                while (ReferenceEquals(Volatile.Read(ref current), channel))
                {
                    if (stopped) { throw new IOException("the keeper's link to its host has ended"); }
                    await Task.Delay(FirstRetry, clock, ct);
                }
            }
        }
    }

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
            stopped = true;
            events.Writer.TryComplete();
            if (Volatile.Read(ref current) is { } last) { await Quietly(last); }
        }
    }

    async Task Pump(IClientChannel channel, CancellationToken ct)
    {
        try { await foreach (var e in channel.Events.ReadAllAsync(ct)) { await events.Writer.WriteAsync(Named(e), ct); } }
        catch (Exception e) when (e is IOException or ObjectDisposedException or ChannelClosedException) { }
    }

    // #10759 review: the host's probe is passed on with the probe id it carries; one without an id goes on under its name alone, which is ignored.
    static string Named(AgentBridge.Transport.ChannelEvent e) => e.Name == AgentBridge.Inbox.Keeper.KeeperEndIfBetween.Probe && e.Data.ValueKind == System.Text.Json.JsonValueKind.Object
        && e.Data.TryGetProperty("probe", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String && Guid.TryParseExact(p.GetString(), "D", out _)
        ? AgentBridge.Inbox.Keeper.KeeperServe.ProbeEvent(p.GetString()!) : e.Name;

    // True once registered (and renamed) over a new connection; false when the host refused the keeper again.
    async Task<bool> ReconnectAsync(CancellationToken ct)
    {
        var wait = FirstRetry;
        while (true)
        {
            await Task.Delay(wait, clock, ct);
            IClientChannel? channel = null;
            var installed = false;
            try
            {
                channel = await connect(ct);
                if (await register(channel, ct) is { } refused)
                {
                    if (refused == Unavailable) { throw new HostUnavailableException(); }
                    log($"keeper: the host refused the keeper's registration again ({refused}); the keeper ends");
                    return false;
                }
                Func<IClientChannel, CancellationToken, Task<string?>>? applied = null;
                IClientChannel? old;
                while (true)
                {
                    // Installed only with the name it was given (none before the session is named): a name recorded meanwhile is applied first.
                    lock (gate)
                    {
                        if (rename == applied) { old = current; current = channel; installed = true; break; }
                        applied = rename;
                    }
                    if (await applied!(channel, ct) is { } unnamed)
                    {
                        if (unnamed == Unavailable) { throw new HostUnavailableException(); }
                        log($"keeper: the host refused the keeper's session again ({unnamed}); the keeper ends");
                        return false;
                    }
                }
                if (old is not null) { await Quietly(old); }
                log("keeper: reconnected to the host");
                _ = SendRaisedAsync(ct);
                return true;
            }
            catch (Exception e) when (e is IOException or TimeoutException or JsonException or HostErrorException or LocalRefusedException
                or InvalidOperationException or UnauthorizedAccessException or HostUnavailableException
                || e is OperationCanceledException && !ct.IsCancellationRequested)
            {
                log($"keeper: no connection to the host yet ({e.GetType().Name}); retrying in {wait.TotalSeconds:0.#} s");
                wait = wait * 2 < LongestRetry ? wait * 2 : LongestRetry;
            }
            // A connection not installed (a refusal, a failure, cancellation mid-registration) goes here, on every path.
            finally { if (!installed && channel is not null) { await Quietly(channel); } }
        }
    }

    public Task RaiseAsync(string? code, CancellationToken ct)
    {
        lock (gate) { raised = code; }
        return SendRaisedAsync(ct);
    }

    // One send at a time, each of the latest code, so an older code never lands after a newer one. Only once the session is named (the host
    // finds it by the launch's session), and nothing to clear on a new connection: the host forgets a keeper's attention when its connection
    // closes. A send that fails is left to the next connection.
    async Task SendRaisedAsync(CancellationToken ct)
    {
        if (Raise is null) { return; }
        try
        {
            await raising.WaitAsync(ct);
            try
            {
                IClientChannel? channel;
                string? code;
                lock (gate)
                {
                    if (rename is null) { return; }
                    (channel, code) = (current, raised);
                }
                if (channel is null || sent == (channel, code) || code is null && !ReferenceEquals(sent.Channel, channel)) { return; }
                // Only an ack is a send: a failure or refusal leaves what the host holds unknown. A refusal for this keeper is final; anything
                // else (a timeout over a connection still up, a host whose headless launch is not up yet) is tried again later.
                sent = (channel, Unknown);
                string? refused;
                try { refused = await Raise(channel, code, ct); }
                catch (Exception e) when (e is IOException or ObjectDisposedException or TimeoutException or JsonException or HostErrorException
                    or LocalRefusedException or InvalidOperationException || e is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    log($"keeper: the keeper's attention was not sent ({e.GetType().Name}); trying again");
                    refused = Unavailable;
                }
                if (refused is null) { sent = (channel, code); }
                else
                {
                    if (refused != Unavailable) { log($"keeper: the host refused the keeper's attention ({refused})"); }
                    else { RetryLater(ct); }
                }
            }
            finally { raising.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    // One retry pending at a time, after the longest reconnect wait: what the host shows is not urgent, and the keeper must not spin.
    void RetryLater(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref retrying, 1) == 1) { return; }
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(LongestRetry, clock, ct); }
            catch (OperationCanceledException) { return; }
            finally { Volatile.Write(ref retrying, 0); }
            await SendRaisedAsync(ct);
        }, CancellationToken.None);
    }

    sealed class HostUnavailableException() : Exception("the host's headless launch is not up yet");

    static async Task Quietly(IClientChannel channel)
    {
        try { await channel.DisposeAsync(); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
    }
}
