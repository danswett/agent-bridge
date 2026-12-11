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
    bool wrongImage;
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

    HostManager Manager(Func<IReadOnlyCollection<int>> package, Func<CancellationToken, Task<LocalChannel>>? connect = null) => new(
        new InstallLayout(app, host.Folder, "test"), tasks, processes,
        connect ?? (ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(100), ct)),
        userId: "test-user", userSid: "test-sid")
    {
        PackageHosts = package,
        InstallHostImage = _ => wrongImage ? Path.Combine(app + "-other", "agent-bridge-host.exe") : new InstallLayout(app, host.Folder, "test").HostExe,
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task Replacement_status_recovery_revalidates_the_reconnected_hosts_identity(bool changedIdentity)
    {
        var closed = false;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (replaced && !closed)
            {
                closed = true;
                if (changedIdentity) { machine = "unrelated-host"; }
                foreach (var channel in host.Channels.OfType<LocalChannel>().Distinct()) { await channel.DisposeAsync(); }
            }
            return host.Status;
        });
        var manager = Manager(() =>
        {
            if (!replaced && host.Sent(HostOps.Stop).Count == 1) { Replace(5151); }
            return host.Sent(HostOps.Stop).Count >= 2 ? [] : [host.Status.ProcessId];
        });
        Task Install() => manager.StopAndApplyAsync(() => { }, () => applies++, abandonUsageProbes: true);

        if (changedIdentity) { await Assert.ThrowsAsync<HostBusyException>(Install); }
        else { await Install(); }

        Assert.True(closed);
        Assert.Equal(changedIdentity ? 0 : 1, applies);
        Assert.Equal(changedIdentity ? 1 : 2, host.Sent(HostOps.Stop).Count);
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData("machine")]
    [InlineData("account")]
    [InlineData("profile")]
    [InlineData("read-only")]
    [InlineData("image")]
    [InlineData("generation")]
    [InlineData("peer")]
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
                wrongImage = changed == "image";
                Replace(5151);
                if (changed == "generation") { processes.StartTimes.Remove(5151); }
            }
            return [host.Status.ProcessId];
        }, ct => replaced && changed == "peer" ? throw new LocalRefusedException("another user")
            : LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(100), ct));

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StopAndApplyAsync(
            () => { }, () => applies++, abandonUsageProbes: true));

        Assert.Equal(0, applies);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
        Assert.False(File.Exists(Journal));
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
        var begins = 0;
        await Assert.ThrowsAsync<UpdateUnderWayException>(() => Manager(() => []).StopAndApplyAsync(() => begins++, () => applies++));
        Assert.Equal(0, begins);
        processes.OnStart = () => host.Start();
        await Manager(() => []).StartAsync();

        Assert.Equal(1, applies);
        Assert.Single(processes.Started);
        Assert.False(File.Exists(Journal));
        Assert.False(File.Exists(Marker));
    }

    [Theory]
    [InlineData(false, false, null)]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, true, null)]
    [InlineData(false, false, "absent")]
    [InlineData(false, false, "status")]
    public async Task A_later_stop_before_the_first_update_stop_preserves_its_marker_and_prevents_apply_or_recovery(bool priorStop, bool failBeforeOwnStop, string? missingIdentity)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Marker)!);
        if (priorStop) { File.WriteAllText(Marker, "an-earlier-stop"); }
        if (missingIdentity == "absent") { await host.StopAsync(); }
        var statusReads = 0;
        if (missingIdentity == "status") { host.On(HostOps.Status, _ => ++statusReads == 1 ? throw new InvalidOperationException("initial status unreadable") : host.Status); }
        processes.OnStart = () => host.Start();
        var begun = false;
        var later = Manager(() => [], missingIdentity is null ? null : _ => throw new HostNotRunningException("no host"));
        string? laterMarker = null;
        var manager = Manager(() =>
        {
            if (laterMarker is null)
            {
                if (missingIdentity is null) { Assert.True(File.Exists(Journal)); }
                later.StopAsync().GetAwaiter().GetResult();
                laterMarker = File.ReadAllText(Marker);
            }
            if (failBeforeOwnStop) { throw new HostBusyException("another profile could not be held"); }
            return [];
        }, ct =>
        {
            if (missingIdentity is not null && begun && laterMarker is null)
            {
                later.StopAsync().GetAwaiter().GetResult();
                laterMarker = File.ReadAllText(Marker);
            }
            return LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(100), ct);
        });

        var failure = await Record.ExceptionAsync(() => manager.StopAndApplyAsync(
            () => begun = true, () => applies++, abandonUsageProbes: true));

        Assert.Equal(0, applies);
        Assert.NotNull(failure);
        if (missingIdentity == "status") { Assert.IsType<HostBusyException>(failure); }
        if (!failBeforeOwnStop && missingIdentity != "status") { Assert.IsAssignableFrom<OperationCanceledException>(failure); }
        Assert.NotNull(laterMarker);
        Assert.Equal(missingIdentity is null ? 1 : 0, host.Sent(HostOps.Stop).Count);
        Assert.Empty(processes.Started);
        Assert.Empty(processes.Killed);
        Assert.Equal(laterMarker, File.ReadAllText(Marker));
        Assert.False(File.Exists(Journal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_later_stop_fences_the_durable_install_before_apply_and_recovery(bool duringReplacement)
    {
        var manager = Manager(() =>
        {
            if (duringReplacement && !replaced && host.Sent(HostOps.Stop).Count == 1) { Replace(5151); }
            return replaced ? [5151] : host.Sent(HostOps.Stop).Count == 0 ? [4242] : [];
        });
        host.On(HostOps.ProbeHold, _ =>
        {
            if (replaced) { File.WriteAllText(Marker, "a-later-stop"); throw new InvalidOperationException("probe refused"); }
            return new ProbeHoldResult(false);
        });
        string? Scan(CancellationToken _)
        {
            if (!duringReplacement && host.Sent(HostOps.Stop).Count > 0) { File.WriteAllText(Marker, "a-later-stop"); }
            return null;
        }

        await Assert.ThrowsAnyAsync<Exception>(() => manager.StopAndApplyAsync(
            () => { }, () => applies++, Scan, abandonUsageProbes: !duringReplacement));

        Assert.Equal(0, applies);
        Assert.Empty(processes.Started);
        Assert.Equal("a-later-stop", File.ReadAllText(Marker));
        Assert.False(File.Exists(Journal));
    }

    [Theory]
    [InlineData("User")]
    [InlineData("Installation")]
    public async Task A_fresh_app_never_recovers_another_accounts_or_installations_transaction(string field)
    {
        await Manager(() => host.Sent(HostOps.Stop).Count == 0 ? [4242] : [])
            .StopAndApplyAsync(() => { }, () => applies++, abandonUsageProbes: true);
        var journal = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Journal))!;
        journal[field] = "another-owner";
        File.WriteAllText(Journal, journal.ToJsonString());
        processes.OnStart = () => host.Start();

        await Assert.ThrowsAsync<HostBusyException>(() => Manager(() => []).StartAsync());

        Assert.Equal(1, applies);
        Assert.Empty(processes.Started);
        Assert.True(File.Exists(Marker));
        Assert.True(File.Exists(Journal));
    }

    public async Task DisposeAsync()
    {
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }
}
