using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host;
using AgentBridge.Transport;
using Xunit;

// Keeper reconnect (DARK): when the host's connection closes (a host restart), the keeper connects again with backoff, registers with the
// same request and nonce, names its session again once it was named, and its host events flow from the new connection. A refusal is final.
// Time is a FakeTimeProvider stepped a second at a time (#7424, #7572 P3): the link's own 1 s to 30 s backoff runs as it does in production,
// in logical time, with no wall-clock delay to race.
public sealed class KeeperLinkTests : IDisposable
{
    readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider clock = new();
    readonly CancellationTokenSource stepping = new();

    public KeeperLinkTests() => _ = Task.Run(async () =>
    {
        while (!stepping.IsCancellationRequested) { clock.Advance(TimeSpan.FromSeconds(1)); await Task.Yield(); await Task.Delay(1); }
    });

    public void Dispose() { stepping.Cancel(); stepping.Dispose(); }

    sealed class Conn : IClientChannel
    {
        public readonly Channel<ChannelEvent> Sent = Channel.CreateUnbounded<ChannelEvent>();
        public readonly TaskCompletionSource Closing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Disposed;
        public string PeerId => "host";
        public string PeerName => "host";
        public string PeerKind => "host";
        public bool IsOpen => !Closing.Task.IsCompleted;
        public Task Closed => Closing.Task;
        public ChannelReader<ChannelEvent> Events => Sent.Reader;
        public Exception? CloseReason => null;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            throw new NotSupportedException();
        public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            throw new NotSupportedException();
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
        public void Send(string name) => Sent.Writer.TryWrite(new(name, 0, default));
        // The host restarts: its end of the pipe goes, and the events stop.
        public void Drop() { Closing.TrySetResult(); Sent.Writer.TryComplete(); }
    }

    readonly List<string> log = [];
    readonly List<string> steps = [];
    readonly Queue<Func<Conn>> connections = new();
    string? registerRefuses, renameRefuses;
    Func<CancellationToken, Task>? registering;

    KeeperLink Link(Func<IClientChannel, string?, CancellationToken, Task<string?>>? raise = null) => new(_ =>
        {
            lock (steps) { steps.Add("connect"); }
            return connections.TryDequeue(out var next) ? Task.FromResult<IClientChannel>(next()) : throw new IOException("no host yet");
        },
        async (channel, c) => { lock (steps) { steps.Add("register"); } if (registering is { } wait) { await wait(c); } return registerRefuses; },
        line => { lock (log) { log.Add(line); } }, clock) { Raise = raise };

    static async Task<string> Next(KeeperLink link) => await link.Events.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    static async Task WaitFor(Func<bool> done)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!done()) { if (DateTime.UtcNow > until) { throw new TimeoutException(); } await Task.Delay(1); }
    }

    [Fact]
    public async Task After_the_hosts_connection_closes_it_reconnects_registers_names_its_session_again_and_its_events_flow()
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        // The host is still restarting for a moment: the first tries find no pipe.
        connections.Enqueue(() => throw new IOException("pipe not there"));
        connections.Enqueue(() => second);
        var link = Link();
        Assert.Same(first, await link.ConnectAsync(default));
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);
        Assert.Null(await link.NameAsync((channel, _) =>
        {
            lock (steps) { steps.Add(ReferenceEquals(channel, first) ? "name first" : ReferenceEquals(channel, second) ? "rename second" : "rename other"); }
            return Task.FromResult(renameRefuses);
        }, default));

        first.Send("keeper.wake");
        Assert.Equal("keeper.wake", await Next(link));
        first.Drop();
        await WaitFor(() => ReferenceEquals(link.Current, second));
        second.Send("keeper.end");
        Assert.Equal("keeper.end", await Next(link));

        Assert.Equal(["connect", "name first", "connect", "connect", "register", "rename second"], steps);
        Assert.True(first.Disposed);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(second.Disposed);
    }

    // A host that refuses the keeper again (another version, a launch row no longer its, a session released) is not tried again, and the
    // keeper ends as the host's end would end it: it must not run on where no host can reach it.
    [Theory]
    [InlineData("register")]
    [InlineData("rename")]
    public async Task A_refusal_on_reconnecting_is_final(string which)
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => second);
        registerRefuses = which == "register" ? "version" : null;
        renameRefuses = which == "rename" ? "session-released" : null;
        var link = Link();
        await link.ConnectAsync(default);
        var running = link.RunAsync(CancellationToken.None);
        renameRefuses = null;
        Assert.Null(await link.NameAsync((_, _) => Task.FromResult(renameRefuses), default));
        renameRefuses = which == "rename" ? "session-released" : null;

        first.Drop();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(second.Disposed);
        Assert.Same(first, link.Current);
        Assert.Contains(log, l => l.Contains(which == "register" ? "version" : "session-released"));
        Assert.Equal(AgentBridge.Inbox.Keeper.KeeperServe.End, await Next(link));
        Assert.False(await link.Events.WaitToReadAsync());
    }

    // #7424 (#7353 P2): right after a host restart its headless composition may not be up yet, and it answers "unavailable". That is not the
    // host refusing this keeper: the keeper retries with backoff, and ends only on a real refusal.
    [Theory]
    [InlineData("register")]
    [InlineData("rename")]
    public async Task An_unavailable_host_on_reconnecting_is_retried_not_final(string which)
    {
        var first = new Conn();
        var busy = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => busy);
        connections.Enqueue(() => second);
        var link = Link();
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);
        var renames = 0;
        Assert.Null(await link.NameAsync((channel, _) =>
        {
            if (ReferenceEquals(channel, first)) { return Task.FromResult<string?>(null); }
            return Task.FromResult<string?>(which == "rename" && Interlocked.Increment(ref renames) == 1 ? "unavailable" : null);
        }, default));
        var registers = 0;
        registering = _ => { if (which == "register" && Interlocked.Increment(ref registers) == 1) { registerRefuses = "unavailable"; } else { registerRefuses = null; } return Task.CompletedTask; };

        first.Drop();
        await WaitFor(() => ReferenceEquals(link.Current, second));
        Assert.True(busy.Disposed);
        Assert.False(running.IsCompleted);
        second.Send("keeper.wake");
        Assert.Equal("keeper.wake", await Next(link));
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // #7424 (#7353 P3): the host refusing the naming call itself (LocalRefusedException, an IOException) is a refusal, not a lost connection:
    // waiting for the next connection would wait forever on one that is still there. #7424 (round 16/17 P3): production's naming call
    // (LocalClient.CallAsync) reports a host's refusal as HostErrorException, never LocalRefusedException; both are refusals.
    [Theory]
    [InlineData("pipe")]
    [InlineData("host")]
    public async Task A_naming_the_host_refuses_at_the_pipe_is_a_refusal_not_a_lost_connection(string how)
    {
        var first = new Conn();
        connections.Enqueue(() => first);
        var link = Link();
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);

        var refused = await link.NameAsync((_, _) => how == "pipe" ? throw new AgentBridge.Local.LocalRefusedException("not-allowed")
            : throw new AgentBridge.Local.HostErrorException("not-allowed"), default).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("not-allowed", refused);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The host restarting while ACP negotiates: the first naming meets a connection that is gone, waits for the next one and names there.
    [Fact]
    public async Task Naming_over_a_connection_that_went_waits_for_the_next_one()
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => second);
        var link = Link();
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);
        var tried = new List<string>();

        var naming = link.NameAsync((channel, _) =>
        {
            if (ReferenceEquals(channel, first)) { tried.Add("first"); first.Drop(); throw new IOException("pipe broken"); }
            tried.Add("second");
            return Task.FromResult<string?>(null);
        }, default);

        Assert.Null(await naming.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["first", "second"], tried);
        Assert.Same(second, link.Current);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // keeper.attention (#7646 PR 2): the keeper's attention reaches the host once its session is named, the latest code once over each
    // connection, so a restarted host shows it again; a clear goes only where a code was raised.
    [Fact]
    public async Task The_raised_attention_is_sent_once_named_and_again_over_each_new_connection()
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => second);
        var raised = new List<(string Where, string? Code)>();
        int Count() { lock (raised) { return raised.Count; } }
        var link = Link((channel, code, _) =>
        {
            lock (raised) { raised.Add((ReferenceEquals(channel, first) ? "first" : "second", code)); }
            return Task.FromResult<string?>(null);
        });
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);

        await link.RaiseAsync("acp-prompt-failed", default);
        Assert.Equal(0, Count());
        Assert.Null(await link.NameAsync((_, _) => Task.FromResult<string?>(null), default));
        await WaitFor(() => Count() == 1);
        await link.RaiseAsync("acp-prompt-failed", default);
        first.Drop();
        await WaitFor(() => Count() == 2);
        await link.RaiseAsync(null, default);
        await link.RaiseAsync(null, default);

        Assert.Equal([("first", "acp-prompt-failed"), ("second", "acp-prompt-failed"), ("second", (string?)null)], raised);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // A send the host did not ack leaves what it holds unknown: a timeout or an unavailable host is tried again, a refusal is not, and a later
    // clear still goes over the same connection, so a recovered session is not left showing the error. The refusal arms no retry, so nothing
    // the stepping clock fires races the clear.
    [Fact]
    public async Task An_unacked_attention_is_tried_again_and_a_later_clear_still_goes()
    {
        var first = new Conn();
        connections.Enqueue(() => first);
        var raised = new List<string?>();
        var answers = new Queue<Func<string?>>([() => throw new TimeoutException(), () => "unavailable", () => null, () => "session-released", () => null]);
        int Count() { lock (raised) { return raised.Count; } }
        var link = Link((_, code, _) =>
        {
            Func<string?> answer;
            lock (raised) { raised.Add(code); answer = answers.Dequeue(); }
            return Task.FromResult(answer());
        });
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);
        Assert.Null(await link.NameAsync((_, _) => Task.FromResult<string?>(null), default));

        await link.RaiseAsync("acp-prompt-stalled", default);
        await WaitFor(() => Count() == 3);
        await link.RaiseAsync("acp-prompt-stalled", default);
        Assert.Equal(3, Count());
        await link.RaiseAsync("acp-prompt-failed", default);
        await link.RaiseAsync(null, default);

        Assert.Equal(["acp-prompt-stalled", "acp-prompt-stalled", "acp-prompt-stalled", "acp-prompt-failed", null], raised);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // Cancelled while a new connection registers: that connection, never installed, is disposed too.
    [Fact]
    public async Task A_connection_cancelled_mid_registration_is_disposed()
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => second);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registering = async c => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, c); };
        var link = Link();
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);

        first.Drop();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(second.Disposed);
        Assert.True(first.Disposed);
    }

    // A naming acked on the old connection but seen only after a reconnect installed the next one, unnamed: it is named there too.
    [Fact]
    public async Task A_naming_acked_across_a_reconnect_is_repeated_on_the_new_connection()
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => second);
        var link = Link();
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);
        var tried = new List<string>();

        var naming = link.NameAsync(async (channel, _) =>
        {
            if (ReferenceEquals(channel, first))
            {
                tried.Add("first");
                first.Drop();
                await WaitFor(() => ReferenceEquals(link.Current, second));
                return null;
            }
            tried.Add("second");
            return null;
        }, default);

        Assert.Null(await naming.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(["first", "second"], tried);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // The opposite order: the old connection's naming is recorded while a reconnect registers its new connection; that connection is named
    // before it is installed.
    [Fact]
    public async Task A_naming_recorded_while_a_reconnect_registers_is_applied_before_the_new_connection_is_installed()
    {
        var first = new Conn();
        var second = new Conn();
        connections.Enqueue(() => first);
        connections.Enqueue(() => second);
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var named = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        registering = async _ => { registered.TrySetResult(); await named.Task; };
        var link = Link();
        await link.ConnectAsync(default);
        using var stop = new CancellationTokenSource();
        var running = link.RunAsync(stop.Token);
        var tried = new List<string>();

        var naming = link.NameAsync(async (channel, _) =>
        {
            lock (tried) { tried.Add(ReferenceEquals(channel, first) ? "first" : "second"); }
            if (ReferenceEquals(channel, first)) { first.Drop(); await registered.Task; }
            return null;
        }, default);
        Assert.Null(await naming.WaitAsync(TimeSpan.FromSeconds(10)));
        named.SetResult();

        await WaitFor(() => ReferenceEquals(link.Current, second));
        Assert.Equal(["first", "second"], tried);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
