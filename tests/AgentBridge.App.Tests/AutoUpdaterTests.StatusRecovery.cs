using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [Trait("Category", "Network")]
    // reconnectFirst: the main link reconnects before the fresh pipe's status read, and the install goes ahead at once;
    // otherwise it is held until the test lets the link reconnect. Left to the runner, either order happened (#8318).
    public async Task An_accepted_install_reconciles_a_closed_status_pipe_and_rechecks_read_only(bool updateNow, bool readOnly, bool reconnectFirst)
    {
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (reconnectFirst) { reconnect.TrySetResult(); }
        var connects = 0;
        linkConnect = async ct =>
        {
            if (Interlocked.Increment(ref connects) > 1) { await reconnect.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        };
        await StartAsync();
        Departs(Committed);
        var lost = connection.ConnectionNumber;
        var closed = 0;
        managerConnect = async ct =>
        {
            // The fresh pipe's status read, after the main link has already reconnected (the order that flaked on CI).
            if (reconnectFirst && Volatile.Read(ref closed) == 1 && Interlocked.Increment(ref closed) == 2)
            {
                await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.ConnectionNumber > lost, "the main link's reconnect");
            }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        };
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == 1)
            {
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
                Volatile.Write(ref closed, 1);
            }
            return host.Status with { ReadOnly = readOnly ? "read-only now" : null };
        });

        if (updateNow) { await NowAsync(); }
        else { await PressAsync(); }
        if (!reconnectFirst)
        {
            Assert.False(updater.Applied);
            reconnect.TrySetResult();
            await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the reconnected fake host");
        }
        await TwoIdleTicksAsync();

        Assert.Null(prefs.UpdateRetryAt);
        if (readOnly)
        {
            Assert.False(updater.Applied);
            Assert.Equal((UpdateOutcome.Refused, ManageReason.ReadOnly, Press),
                (auto.State.Last!.Outcome, auto.State.Last.Code, auto.State.Last.Request));
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        else
        {
            Assert.True(updater.Applied);
            Assert.Equal(Press, prefs.UpdateRequest);
            Assert.Single(host.Sent(HostOps.Stop));
            Assert.Equal(updateNow ? [Press] : [], Departed());
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Status_pipe_recovery_keeps_an_accepted_Update_now_past_its_confirmation_window()
    {
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connects = 0;
        linkConnect = async ct =>
        {
            if (Interlocked.Increment(ref connects) > 1) { await reconnect.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        };
        await StartAsync();
        Departs(Committed);
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == 1)
            {
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            else if (reads == 2) { time.Advance(UpdateProtocol.NowLife); }
            return host.Status;
        });

        var until = time.GetUtcNow() + UpdateProtocol.NowLife;
        await NowAsync();
        await auto.TickAsync();

        Assert.True(time.GetUtcNow() >= until);
        Assert.False(updater.Applied);
        Assert.Null(auto.State.Last);
        Assert.Equal((Press, true), (auto.State.Request, auto.State.RequestNow));
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Empty(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));

        reconnect.TrySetResult();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the reconnected fake host");
        await TwoIdleTicksAsync();
        await auto.TickAsync();

        Assert.True(updater.Applied);
        Assert.Equal(Press, prefs.UpdateRequest);
        Assert.Null(prefs.UpdateRetryAt);
        Assert.Equal([Press], Departed());
        Assert.Single(host.Sent(HostOps.Stop));
    }

    // linkLate: the fresh pipe's status answers while the closed link, its posts held, still says Connected (the order
    // that flaked on CI); otherwise only once the link has seen its closure.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [Trait("Category", "Network")]
    public async Task A_late_status_closure_keeps_the_accepted_install_until_its_main_link_reconnects(bool peerRefuses, bool linkLate)
    {
        var reconnect = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connects = 0;
        linkConnect = async ct =>
        {
            if (Interlocked.Increment(ref connects) > 1)
            {
                await reconnect.Task.WaitAsync(ct);
                if (peerRefuses) { throw new LocalRefusedException("peer refused"); }
            }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        };
        var posts = new HeldPosts();
        linkUi = posts;
        await StartAsync();
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            // The install's own read closes the main link; the read after it is the fresh pipe's.
            if (++reads == 3)
            {
                if (linkLate) { posts.Hold(); }
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct()) { await channel.DisposeAsync(); }
            }
            else if (reads == 4 && !linkLate) { await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the closed main link"); }
            return host.Status;
        });

        await PressAsync();
        posts.Release();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the closed main link");
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Empty(host.Sent(HostOps.Stop));
        await auto.TickAsync();
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        reconnect.TrySetResult();
        await Wait.UntilAsync(() => peerRefuses ? connection.State == LinkState.Refused
            : connection.State == LinkState.Connected && connection.Sessions.Complete, "the main link");
        await TwoIdleTicksAsync();

        Assert.Null(prefs.UpdateRetryAt);
        if (peerRefuses)
        {
            Assert.False(updater.Applied);
            Assert.NotNull(auto.State.Last);
            Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        else
        {
            Assert.True(updater.Applied);
            Assert.Equal(Press, prefs.UpdateRequest);
            Assert.Single(host.Sent(HostOps.Stop));
        }
    }

    // A link's UI posts, held back in order while a test says, then let go in that order.
    sealed class HeldPosts : IUiDispatcher
    {
        readonly LockedDispatcher ui = new();
        readonly List<Action> held = [];
        bool holding;

        public void Post(Action action)
        {
            lock (held) { if (holding) { held.Add(action); return; } }
            ui.Post(action);
        }

        public void Hold() { lock (held) { holding = true; } }

        public void Release()
        {
            while (true)
            {
                Action[] run;
                lock (held)
                {
                    if (held.Count == 0) { holding = false; return; }
                    run = [.. held];
                    held.Clear();
                }
                foreach (var action in run) { ui.Post(action); }
            }
        }
    }
}
