using AgentBridge.Host;
using AgentBridge.Transport;
using Xunit;

// L4 of headless launch (inbox-contract §6, MESSAGING's stop seam #7191): the host reaches a session's keeper on the keeper's own pipe connection,
// recorded when its registration is acked. Ending sends keeper.end (StopService then waits on the process and terminates past the grace, as
// after /exit); a wake sends keeper.wake. A session with no connected keeper is answered false, never guessed.
public sealed class KeeperChannelsTests
{
    const string Session = "6c3f8d2e-1b4a-4f5e-9a7b-2d1c0e9f8a76";
    readonly Guid request = Guid.NewGuid();

    internal sealed class Chan : IProtocolChannel
    {
        public readonly List<string> Sent = [];
        // Continuations run inline on close, so the forgetting is done when SetResult returns (no sleeps).
        public readonly TaskCompletionSource Closing = new();
        public Exception? Fails;
        public string PeerId => "keeper";
        public string PeerName => "keeper";
        public string PeerKind => "keeper";
        public bool IsOpen => !Closing.Task.IsCompleted;
        public Task Closed => Closing.Task;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Fails is { } e ? Task.FromException<long>(e) : Send(name);
        Task<long> Send(string name) { Sent.Add(name); return Task.FromResult(0L); }
    }

    KeeperChannels Channels() => new(s => s == Session ? request : null);

    [Fact]
    public async Task End_and_wake_reach_the_keeper_of_the_sessions_launch()
    {
        var channels = Channels();
        var keeper = new Chan();
        channels.Registered(request, keeper);

        Assert.True(await channels.WakeAsync(Session, default));
        Assert.True(await channels.EndAsync(Session, default));
        Assert.Equal(["keeper.wake", "keeper.end"], keeper.Sent);
    }

    [Fact]
    public async Task No_connected_keeper_or_an_unknown_session_is_answered_false()
    {
        var channels = Channels();
        Assert.False(await channels.EndAsync(Session, default));

        var keeper = new Chan();
        channels.Registered(request, keeper);
        Assert.False(await channels.EndAsync("0e7a2b1c-3d4f-4a5b-8c6d-7e8f9a0b1c2d", default));

        keeper.Closing.SetResult();
        Assert.False(await channels.EndAsync(Session, default));
        Assert.Empty(keeper.Sent);
    }

    [Fact]
    public async Task A_reconnected_keeper_replaces_the_old_connection()
    {
        var channels = Channels();
        var before = new Chan();
        var after = new Chan();
        channels.Registered(request, before);
        channels.Registered(request, after);
        before.Closing.SetResult();

        Assert.True(await channels.EndAsync(Session, default));
        Assert.Empty(before.Sent);
        Assert.Equal(["keeper.end"], after.Sent);
    }

    // A connection that broke between the open check and the send is the same as none: the stop then terminates the keeper.
    [Fact]
    public async Task A_send_on_a_broken_connection_is_answered_false()
    {
        var channels = Channels();
        channels.Registered(request, new Chan { Fails = new IOException("pipe broken") });
        Assert.False(await channels.EndAsync(Session, default));
        Assert.False(await channels.WakeAsync(Session, default));
    }
}
