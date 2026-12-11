using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Local;
using Xunit;

public sealed partial class HostManagerTests
{
    [Theory]
    [InlineData("owned")]
    [InlineData("missing")]
    [InlineData("reused-pid")]
    [InlineData("other-installation")]
    [InlineData("unknown-start")]
    [InlineData("corrupt")]
    [InlineData("unknown-version")]
    [InlineData("other-account-root")]
    public async Task Durable_probe_ownership_survives_pipe_death_before_the_hold(string ownership)
    {
        const int pid = 7351;
        var root = Path.Combine(app, "profiles");
        var ownerFolder = Path.Combine(root, "other");
        var ownerFile = Path.Combine(root, "usage-probes", "owners", $"{pid}.json");
        Directory.CreateDirectory(Path.GetDirectoryName(ownerFile)!);
        if (ownership != "missing")
        {
            File.WriteAllText(ownerFile, ownership == "corrupt" ? "{" : JsonSerializer.Serialize(new
            {
                Version = ownership == "unknown-version" ? 2 : 1,
                Installation = ownership == "other-installation" ? Path.Combine(app, "elsewhere") : app,
                Profile = ownership == "other-account-root" ? Path.Combine(app, "another-account", "other") : ownerFolder,
                StartedTicks = Make.T0.UtcTicks
            }));
        }
        if (ownership == "owned") { InstallationProbeOwnership.Register(root, app, ownerFolder, pid, Make.T0); }
        processes.Alive.Add(pid);
        if (ownership != "unknown-start")
        {
            processes.StartTimes[pid] = ownership == "reused-pid" ? Make.T0.AddSeconds(1) : Make.T0;
        }
        var connections = 0;
        var m = new HostManager(new InstallLayout(app, root, "test"), tasks, processes,
            _ => throw new IOException("own host is absent"), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => [pid],
            OtherProfiles = () => [ownerFolder],
            ConnectTo = (_, _) =>
            {
                connections++;
                throw new IOException("pipe died before the probe hold");
            },
            Elevated = () => false,
            LaptopReason = () => null,
            StartTimeout = TimeSpan.FromMilliseconds(20),
            Poll = TimeSpan.FromMilliseconds(1),
        };
        var applied = false;
        Task Apply() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);
        if (ownership == "owned")
        {
            await Apply();
            Assert.True(applied);
            Assert.Equal(0, connections);
            Assert.Contains(pid, processes.Alive);
        }
        else
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(Apply);
            Assert.IsType<HostBusyException>(error.InnerException);
            Assert.False(applied);
        }
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unreachable_own_profile_host_is_not_stopped_by_a_durable_ownership_record(bool abandon)
    {
        const int pid = 7352;
        var root = Path.Combine(app, "profiles");
        var m = new HostManager(new InstallLayout(app, root, "test"), tasks, processes,
            _ => throw new IOException("own host status is unreadable"), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            PackageHosts = () => [pid],
            OtherProfiles = () => [],
            Elevated = () => false,
            LaptopReason = () => null,
            StartTimeout = TimeSpan.FromMilliseconds(20),
            Poll = TimeSpan.FromMilliseconds(1),
        };
        InstallationProbeOwnership.Register(root, app, m.Layout.ProfileFolder, pid, Make.T0);
        processes.Alive.Add(pid);
        processes.StartTimes[pid] = Make.T0;
        var applied = false;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false, abandonUsageProbes: abandon));

        Assert.IsType<HostBusyException>(error.InnerException);
        Assert.False(applied);
        Assert.Empty(processes.Killed);
        Assert.Contains(pid, processes.Alive);
    }
}
