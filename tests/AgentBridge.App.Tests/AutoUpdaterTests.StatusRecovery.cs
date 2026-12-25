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
    public async Task An_accepted_install_reconciles_a_closed_status_pipe_and_rechecks_read_only(bool updateNow, bool readOnly, bool linkBackFirst)
    {
        await StartAsync();
        Departs(Committed);
        var before = connection.ConnectionNumber;
        // #8318: the main link can be back before the fresh pipe's read has answered, and the install
        // then goes on in the press's own tick and stops the host, which nothing here starts again.
        if (linkBackFirst)
        {
            managerConnect = async ct =>
            {
                // Not after the Stop: the post-Stop IsRunningAsync probe (HostManager) must find no host at once, and the main
                // link, which may already have seen the stop, would never come back for it.
                if (host.Sent(HostOps.Status).Count > 0 && host.Sent(HostOps.Stop).Count == 0)
                {
                    await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.ConnectionNumber > before, "the main link back first");
                }
                return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
            };
        }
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
            return host.Status with { ReadOnly = readOnly ? "read-only now" : null };
        });

        // Seen as it happens: once the install goes on, the host it stops never comes back, so a look
        // at the link afterwards can miss the reconnect (#8318).
        var back = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Changed += () => { if (connection.State == LinkState.Connected && connection.ConnectionNumber > before) { back.TrySetResult(); } };
        var stoppedOn = 0L;
        host.StopsWhenAsked(_ => Interlocked.Exchange(ref stoppedOn, connection.ConnectionNumber));

        if (updateNow) { await NowAsync(); }
        else { await PressAsync(); }
        // Twice on CI (#8319) the link was not made again in 20 s; what it and the updater said then, to find where it stopped.
        await Wait.UntilAsync(() => back.Task.IsCompleted, "the reconnected fake host",
            why: () => $"link {connection.State} ({connection.StateDetail}); host listening {host.Listening}; status reads {Volatile.Read(ref reads)}; "
                + $"link log: {string.Join(" | ", linkLog.TakeLast(12))}; updater log: {string.Join(" | ", log.ToArray().TakeLast(12))}");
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
            // Never on the link whose read failed: only once it had been replaced.
            Assert.True(Interlocked.Read(ref stoppedOn) > before, $"stopped on connection {stoppedOn}, the lost one was {before}");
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
