using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class InstallOwnershipTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly FakeTasks tasks = new();
    readonly FakeProcesses processes = new();
    readonly string app = Path.Combine(Path.GetTempPath(), "ab-install-" + Guid.NewGuid().ToString("N"));
    string machine = "host-id";
    bool replaced;
    int applies;
    string Journal => Path.Combine(host.Folder, "test", "host.update.json");
    string Marker => Path.Combine(host.Folder, "test", HostLauncherContract.StopMarker);

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host"), "");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), "");
        processes.StartTimes[4242] = Make.T0;
        host.On(Ops.Hello, _ => new HelloResult(1,
            new MachineInfo(machine, "Test PC", "windows", "0.1.0", Instance: replaced ? "replacement" : "original"), [HostOps.Capability]));
        host.StopsWhenAsked();
        host.Start();
        return Task.CompletedTask;
    }

    HostManager Manager(Func<IReadOnlyCollection<int>> package) => new(
        new InstallLayout(app, host.Folder, "test"), tasks, processes,
        ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(100), ct),
        userId: "test-user", userSid: "test-sid")
    {
        PackageHosts = package,
        OtherProfiles = () => [],
        Elevated = () => false,
        Poll = TimeSpan.FromMilliseconds(5),
        StartTimeout = TimeSpan.FromSeconds(2),
        StopTimeout = TimeSpan.FromSeconds(2),
        ProbeWait = TimeSpan.FromSeconds(2),
    };

    void Replace(int pid)
    {
        replaced = true;
        host.Status = host.Status with { ProcessId = pid, StartedAt = Make.T0.AddSeconds(5) };
        processes.StartTimes[pid] = Make.T0.AddSeconds(5);
        host.Start();
    }

    [Theory]
    [InlineData(4242, false)]
    [InlineData(5151, false)]
    [InlineData(4242, true)]
    [InlineData(5151, true)]
    public async Task An_install_reconciles_its_own_replacement_instead_of_trusting_or_rejecting_a_stale_pid(int pid, bool duringScan)
    {
        IReadOnlyCollection<int> Package()
        {
            if (!duringScan && !replaced && host.Sent(HostOps.Stop).Count == 1) { Replace(pid); }
            return host.Sent(HostOps.Stop).Count >= (replaced ? 2 : 1) ? [] : [host.Status.ProcessId];
        }
        var manager = Manager(Package);
        string? Scan(CancellationToken _)
        {
            if (duringScan && !replaced && host.Sent(HostOps.Stop).Count == 1) { Replace(pid); }
            return null;
        }

        await manager.StopAndApplyAsync(() => { }, () => applies++, Scan, abandonUsageProbes: true);

        Assert.Equal(1, applies);
        Assert.Equal(2, host.Sent(HostOps.Stop).Count);
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData("machine")]
    [InlineData("account")]
    [InlineData("profile")]
    [InlineData("read-only")]
    public async Task A_replacement_with_changed_authority_is_never_stopped_or_installed(string changed)
    {
        var manager = Manager(() =>
        {
            if (!replaced && host.Sent(HostOps.Stop).Count == 1)
            {
                if (changed == "machine") { machine = "unrelated-host"; }
                if (changed == "account") { host.Status = host.Status with { Account = new HostAccount("other", "other-account") }; }
                if (changed == "profile") { host.Status = host.Status with { Profile = "other-profile" }; }
                if (changed == "read-only") { host.Status = host.Status with { ReadOnly = "owner hold" }; }
                Replace(5151);
            }
            return [host.Status.ProcessId];
        });

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StopAndApplyAsync(
            () => { }, () => applies++, abandonUsageProbes: true));

        Assert.Equal(0, applies);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    [Fact]
    public async Task Install_ownership_is_durable_before_stop_and_a_fresh_app_recovers_the_host_without_replaying_apply()
    {
        JsonElement recorded = default;
        host.StopsWhenAsked(_ => recorded = JsonDocument.Parse(File.ReadAllText(Journal)).RootElement.Clone());
        var manager = Manager(() => host.Sent(HostOps.Stop).Count == 0 ? [4242] : []);
        await manager.StopAndApplyAsync(() => { }, () => applies++, abandonUsageProbes: true);

        Assert.Contains("host-id", recorded.GetRawText(), StringComparison.Ordinal);
        Assert.True(File.Exists(Journal));
        processes.OnStart = () => host.Start();
        await Manager(() => []).StartAsync();

        Assert.Equal(1, applies);
        Assert.Single(processes.Started);
        Assert.False(File.Exists(Journal));
        Assert.False(File.Exists(Marker));
    }

    [Fact]
    public async Task A_later_stop_fences_the_durable_install_before_apply_and_recovery()
    {
        var manager = Manager(() => host.Sent(HostOps.Stop).Count == 0 ? [4242] : []);
        string? Scan(CancellationToken _)
        {
            if (host.Sent(HostOps.Stop).Count > 0) { File.WriteAllText(Marker, "a-later-stop"); }
            return null;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StopAndApplyAsync(
            () => { }, () => applies++, Scan, abandonUsageProbes: true));

        Assert.Equal(0, applies);
        Assert.Empty(processes.Started);
        Assert.Equal("a-later-stop", File.ReadAllText(Marker));
    }

    public async Task DisposeAsync()
    {
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }
}
