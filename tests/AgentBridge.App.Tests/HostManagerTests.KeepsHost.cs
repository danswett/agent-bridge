using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// D3c (update-coordinator.md C3): a slot install leaves the hosts running and waits for no installation file, but is
// still one install at a time.
public sealed partial class HostManagerTests
{
    [Fact]
    public async Task A_slot_install_applies_without_stopping_the_host()
    {
        host.StopsWhenAsked();
        host.Start();
        var (begun, applied) = (false, false);

        await manager.StopAndApplyAsync(() => begun = true, () => applied = true, keepsHostRunning: true).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal((true, true), (begun, applied));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(await manager.IsRunningAsync());
        Assert.False(manager.UpdateUnderWay);
    }

    [Fact]
    public async Task A_slot_install_gives_way_to_a_legacy_install_that_owns_the_installation()
    {
        Directory.CreateDirectory(manager.Layout.ProfileFolder);
        File.WriteAllText(Path.Combine(manager.Layout.ProfileFolder, "host.update.json"), "{}");
        var applied = false;

        await Assert.ThrowsAsync<UpdateUnderWayException>(() => manager.StopAndApplyAsync(() => { }, () => applied = true, keepsHostRunning: true));

        Assert.False(applied);
    }

    [Fact]
    public async Task While_a_slot_install_applies_it_is_under_way_and_a_second_one_is_refused()
    {
        using var release = new ManualResetEventSlim();
        using var applying = new ManualResetEventSlim();
        var first = Task.Run(() => manager.StopAndApplyAsync(() => { }, () => { applying.Set(); release.Wait(TimeSpan.FromSeconds(10)); }, keepsHostRunning: true));
        Assert.True(applying.Wait(TimeSpan.FromSeconds(10)));

        Assert.True(await Task.Run(() => manager.UpdateUnderWay).WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAsync<UpdateUnderWayException>(() => manager.StopAndApplyAsync(() => { }, () => { }, keepsHostRunning: true).WaitAsync(TimeSpan.FromSeconds(5)));
        release.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(manager.UpdateUnderWay);
    }

    [Fact]
    public async Task A_slot_install_that_fails_leaves_no_install_under_way()
    {
        await Assert.ThrowsAsync<IOException>(() => manager.StopAndApplyAsync(() => { }, () => throw new IOException("slot"), keepsHostRunning: true));
        var applied = false;

        await manager.StopAndApplyAsync(() => { }, () => applied = true, keepsHostRunning: true);

        Assert.True(applied);
    }
}
