using AgentBridge.App.Core;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_durable_installation_owner_does_not_need_the_updaters_hold_RPC(bool automatic)
    {
        if (automatic) { InstallBetweenTurns(); }
        await StartAsync();
        manager = Manager(packageNow: () => host.Sent(HostOps.Stop).Count == 0 ? [4242] : []);
        InstallationProbeOwnership.Register(manager.Layout.DataRoot, app, manager.Layout.ProfileFolder, 4242, Make.T0);
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        host.On(HostOps.ProbeHold, _ => throw new IOException("quota-hold RPC pipe died before hold"));

        if (!automatic) { await AskedAsync(UpdateAskKind.Install); }
        await TwoIdleTicksAsync();
        await Wait.UntilAsync(() => updater.Applied || host.Sent(HostOps.ProbeHold).Count > 0, "the install or quota-hold veto");

        Assert.True(updater.Applied, auto.State.Waiting);
        Assert.Empty(host.Sent(HostOps.ProbeHold));
        Assert.True(Assert.Single(host.Sent(HostOps.Stop)).GetProperty("abandonUsageProbes").GetBoolean());
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("mixed")]
    public async Task An_unverified_installation_owner_still_needs_the_updaters_hold_RPC(string owner)
    {
        await StartAsync();
        int[] package = owner switch { "none" => [], "mixed" => [4242, 4343], _ => [4242] };
        manager = Manager(package: package);
        if (owner is "stale" or "mixed")
        {
            InstallationProbeOwnership.Register(manager.Layout.DataRoot, app, manager.Layout.ProfileFolder, 4242,
                owner == "stale" ? Make.T0.AddSeconds(-1) : Make.T0);
        }
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        host.On(HostOps.ProbeHold, _ => throw new IOException("quota-hold RPC pipe died before hold"));

        await AskedAsync(UpdateAskKind.Install);
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.NotEmpty(host.Sent(HostOps.ProbeHold));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }
}
