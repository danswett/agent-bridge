using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #6497: one shared installation's update is one transaction for its same-account profiles.
public sealed partial class HostManagerTests
{
    HostManager SharedInstall(Func<string, CancellationToken, Task<LocalChannel>> connectTo) => new(manager.Layout, tasks, processes,
        ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
    {
        PackageHosts = () => processes.Alive.ToArray(),
        OtherProfiles = () => [Path.Combine(manager.Layout.DataRoot, "other")],
        ConnectTo = connectTo,
        Elevated = () => false,
        LaptopReason = () => null,
        StartTimeout = TimeSpan.FromSeconds(5),
        Poll = TimeSpan.FromMilliseconds(20),
    };

    // Neither host's process can be looked at from here: only a pipe can say whose each is.
    static readonly PackageProcesses.Observed[] HiddenHosts =
        [new(4242, "agent-bridge-host", null, null) { StartedAt = Make.T0 }, new(4343, "agent-bridge-host", null, null) { StartedAt = Make.T0.AddSeconds(1) }];

    void TwoProfileHosts(FakeHost other, HostAccount? account)
    {
        host.Status = host.Status with { Account = new HostAccount("octo", "1") };
        other.Status = other.Status with { ProcessId = 4343, Account = account };
        other.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false, null));
        other.StopsWhenAsked(_ => processes.Alive.Remove(4343));
        other.Start();
        processes.Alive.UnionWith([4242, 4343]);
        processes.StartTimes[4242] = Make.T0;
        processes.StartTimes[4343] = Make.T0.AddSeconds(1);
        host.StopsWhenAsked(_ => processes.Alive.Remove(4242));
        host.Start();
        Directory.CreateDirectory(Path.Combine(manager.Layout.DataRoot, "other"));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Same_account_profiles_update_once_and_the_next_start_restores_both_hosts()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await m.ProveParticipantsAsync();
        Assert.Null(PackageProcesses.Others(app, "test", 10, null, HiddenHosts, m.Participants));
        var applied = 0;
        await m.StopAndApplyAsync(() => { }, () => applied++, waitForFiles: false);

        Assert.Equal(1, applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.NotEmpty(other.Sent(HostOps.ProbeHold));
        // The participant leaves through its own delivery-fenced planned stop, never only by Update.exe's kill.
        Assert.True(Assert.Single(other.Sent(HostOps.Stop)).GetProperty("plannedReplacement").GetBoolean());

        // Update.exe ends every process of the installation; the new app's start brings both back.
        await other.StopAsync();
        processes.Alive.Remove(4343);
        processes.OnStart = () => (processes.Started[^1].Args[^1] == "other" ? other : host).Start();
        await SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct)).StartAsync();

        Assert.Equal(["serve --profile other", "serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task A_durable_probe_owner_still_proves_its_account_over_a_live_pipe(bool sameAccount)
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", sameAccount ? "1" : "2"));
        AgentBridge.Host.Core.Usage.InstallationProbeOwnership.Register(manager.Layout.DataRoot, app,
            Path.Combine(manager.Layout.DataRoot, "other"), 4343, Make.T0.AddSeconds(1));
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));
        var applied = false;
        var journal = Path.Combine(manager.Layout.ProfileFolder, "host.update.json");

        if (sameAccount)
        {
            await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);
            Assert.Contains("\"Participants\":\"other\"", File.ReadAllText(journal));
        }
        else
        {
            await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));
            Assert.Empty(host.Sent(HostOps.Stop));
            Assert.False(File.Exists(journal));
        }

        Assert.Equal(sameAccount, applied);
        // Durable ownership spares the probe wait either way, never the participant's own stop.
        Assert.Empty(other.Sent(HostOps.ProbeHold));
        Assert.Equal(sameAccount ? 1 : 0, other.Sent(HostOps.Stop).Count);
        Assert.Empty(processes.Killed);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_whose_delivery_outlasts_its_fence_keeps_the_update_back_and_is_never_cut()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        other.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        processes.OnStart = () => host.Start();
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));
        var applied = false;

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));

        // The same refusal as this profile's host's, so the update backs off (#6493) rather than failing.
        Assert.Equal(HostStopRequest.DeliveryBusy, refused.Message);
        Assert.False(applied);
        Assert.Single(other.Sent(HostOps.Stop));
        Assert.Contains(4343, processes.Alive);
        Assert.Empty(processes.Killed);
        Assert.Equal(["serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_unreachable_at_the_hand_over_but_still_running_keeps_the_update_back()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var gone = false;
        other.On(HostOps.ProbeHold, _ => { Volatile.Write(ref gone, host.Sent(HostOps.Stop).Count > 0); return new ProbeHoldResult(false, null); });
        processes.OnStart = () => host.Start();
        var m = SharedInstall((_, ct) => Volatile.Read(ref gone)
            ? throw new IOException("its pipe hung")
            : LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));
        var applied = false;

        var busy = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));

        Assert.Contains("pid 4343", busy.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.Empty(other.Sent(HostOps.Stop));
        Assert.Equal(["serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_stopped_for_an_update_that_then_fails_is_started_again_at_once()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        processes.OnStart = () => (processes.Started[^1].Args[^1] == "other" ? other : host).Start();
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => m.StopAndApplyAsync(() => { }, () => throw new InvalidOperationException("apply failed"), waitForFiles: false));

        Assert.Single(other.Sent(HostOps.Stop));
        Assert.Equal(["serve --profile other", "serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    [Theory]
    [InlineData("another-account")]
    [InlineData("signed-out")]
    [InlineData("unreachable")]
    [Trait("Category", "Network")]
    public async Task A_host_of_another_account_or_unproved_is_never_held_stopped_or_updated(string kind)
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, kind == "another-account" ? new HostAccount("someone", "2") : null);
        var m = SharedInstall((_, ct) => kind == "unreachable"
            ? throw new IOException("refused at another elevation")
            : LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await m.ProveParticipantsAsync();
        Assert.Equal([4242], m.Participants.Keys);
        Assert.NotNull(PackageProcesses.Others(app, "test", 10, null, HiddenHosts, m.Participants));
        var applied = false;
        await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));

        Assert.False(applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(other.Sent(HostOps.ProbeHold));
        Assert.Empty(other.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }
}
