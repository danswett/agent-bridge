using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class HostManagerTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Category", "Network")]
    public async Task An_update_reconnects_a_closed_status_pipe_without_losing_its_original_host(int failOnRead)
    {
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StopTimeout = TimeSpan.FromSeconds(1),
            Poll = TimeSpan.FromMilliseconds(10),
            PackageHosts = () => processes.Alive.Contains(4242) ? [4242] : [],
            OtherProfiles = () => [],
            Elevated = () => false,
        };
        processes.Alive.Add(4242);
        processes.StartTimes[4242] = Make.T0;
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == failOnRead)
            {
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            return host.Status;
        });
        host.StopsWhenAsked(_ => processes.Alive.Remove(4242));
        host.Start();
        var applied = false;

        await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);

        Assert.True(applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Status_recovery_is_bounded_and_never_retries_a_peer_refusal(bool refuse)
    {
        var connects = 0;
        var m = new HostManager(manager.Layout, tasks, processes, ct =>
        {
            connects++;
            if (refuse && connects > 1) { throw new LocalRefusedException("peer refused"); }
            if (connects > 3) { throw new InvalidOperationException("retry budget exceeded"); }
            return LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001");
        Hermetic(m);
        host.OnAsync(HostOps.Status, async _ =>
        {
            foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct())
            {
                await channel.DisposeAsync();
            }
            return host.Status;
        });
        host.Start();

        if (refuse) { await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAsync()); }
        else { await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync()); }

        Assert.Equal(refuse ? 2 : 3, connects);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.False(File.Exists(StopMarker));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Status_recovery_reholds_another_profile_before_applying_the_update()
    {
        await using var other = new FakeHost();
        other.Status = other.Status with { ProcessId = 4343 };
        var reads = 0;
        other.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == 1)
            {
                foreach (var channel in other.Channels.OfType<LocalChannel>().Distinct())
                {
                    await channel.DisposeAsync();
                }
            }
            return other.Status;
        });
        other.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false, null));
        other.Start();
        processes.Alive.UnionWith([4242, 4343]);
        processes.StartTimes[4242] = Make.T0;
        processes.StartTimes[4343] = Make.T0.AddSeconds(1);
        host.StopsWhenAsked(_ => processes.Alive.Remove(4242));
        host.Start();
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => processes.Alive.ToArray(),
            OtherProfiles = () => [other.Folder],
            ConnectTo = (_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            Elevated = () => false,
        };
        var applied = false;

        await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);

        Assert.True(applied);
        Assert.NotEmpty(other.Sent(HostOps.ProbeHold));
        Assert.Empty(other.Sent(HostOps.Stop));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Status_recovery_honors_its_shared_deadline_and_the_callers_cancellation(bool callerCancels)
    {
        var clock = new FakeTimeProvider(Make.T0);
        using var cancellation = new CancellationTokenSource();
        var m = new HostManager(manager.Layout, tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            Time = clock,
            ProbeCallTimeout = TimeSpan.FromMinutes(1),
        };
        Hermetic(m);
        host.On(HostOps.Status, _ =>
        {
            if (callerCancels) { cancellation.Cancel(); }
            else { clock.Advance(TimeSpan.FromMinutes(1)); }
            return host.Status;
        });
        host.StopsWhenAsked();
        host.Start();

        if (callerCancels) { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => m.StopAsync(cancellation.Token)); }
        else { await Assert.ThrowsAsync<HostBusyException>(() => m.StopAsync()); }

        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(File.Exists(StopMarker));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_host_that_exits_during_status_recovery_can_still_be_stopped_on_purpose(bool update)
    {
        var answering = true;
        var m = new HostManager(manager.Layout, tasks, processes, ct => answering
            ? LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct)
            : throw new HostNotRunningException("the host exited"),
            userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => processes.Alive.ToArray(),
            OtherProfiles = () => [],
            Elevated = () => false,
        };
        processes.Alive.Add(4242);
        processes.StartTimes[4242] = Make.T0;
        var reads = 0;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (++reads == (update ? 2 : 1))
            {
                answering = false;
                processes.Alive.Remove(4242);
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct()) { await channel.DisposeAsync(); }
            }
            return host.Status;
        });
        host.Start();
        var applied = false;

        if (update) { await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false); }
        else { await m.StopAsync(); }

        Assert.Equal(update, applied);
        Assert.True(File.Exists(StopMarker));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }
}
