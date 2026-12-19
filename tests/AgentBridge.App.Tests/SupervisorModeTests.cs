using System.Diagnostics;
using System.Text.Json;
using AgentBridge.HostLauncher;
using AgentBridge.Local;
using AgentBridge.Local.Supervisor;
using AgentBridge.Local.Updates;
using Xunit;

public sealed class SupervisorModeTests : IDisposable
{
    readonly string home = Path.Combine(Path.GetTempPath(), "ab-sup-" + Guid.NewGuid().ToString("N"));
    readonly List<string> logged = [];
    string Root => Path.Combine(home, "install");
    string Profiles => Path.Combine(home, "profiles");

    public SupervisorModeTests()
    {
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(Profiles);
    }

    public void Dispose() { try { Directory.Delete(home, true); } catch (IOException) { } }

    Task<int> Run(CancellationToken stop) => SupervisorMode.RunAsync(Root, Profiles, m => { lock (logged) { logged.Add(m); } }, stop);

    void Own() => File.WriteAllText(Path.Combine(Root, UpdateOwner.FileName), """{"Owner":"supervisor"}""");

    [Fact]
    public void Only_the_supervise_verb_is_this_mode()
    {
        Assert.True(SupervisorMode.Requested(["supervise"]));
        Assert.False(SupervisorMode.Requested(["serve", "--profile", "supervise"]));
        Assert.False(SupervisorMode.Requested([]));
    }

    [Fact]
    public async Task Until_the_owner_is_the_supervisor_it_changes_nothing_and_serves_nothing()
    {
        File.WriteAllText(Path.Combine(Root, UpdateOwner.FileName), """{"Owner":"app"}""");
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        Assert.Equal(0, await Run(stop.Token));
        Assert.False(stop.IsCancellationRequested);
        Assert.Contains(logged, m => m.Contains(UpdateOwner.FileName, StringComparison.Ordinal));
        await Assert.ThrowsAnyAsync<IOException>(() => LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromMilliseconds(300)));
        Assert.Equal(["install"], Directory.GetFileSystemEntries(home).Select(Path.GetFileName).Where(n => n != "profiles"));
        Assert.Equal([UpdateOwner.FileName], Directory.GetFileSystemEntries(Root).Select(Path.GetFileName));
    }

    [Fact]
    public async Task It_reports_each_profiles_host_and_refuses_control_from_anyone_else()
    {
        Own();
        var stopped = Directory.CreateDirectory(Path.Combine(Profiles, "a")).FullName;
        File.WriteAllText(Path.Combine(stopped, HostLauncherContract.StopMarker), "");
        var running = Directory.CreateDirectory(Path.Combine(Profiles, "b")).FullName;
        using (var self = Process.GetCurrentProcess())
        {
            File.WriteAllText(Path.Combine(running, HostLauncherContract.LauncherRecord),
                HostLauncherContract.FormatLauncher(self.Id, self.StartTime.ToUniversalTime()));
        }
        var gone = Directory.CreateDirectory(Path.Combine(Profiles, "c")).FullName;
        File.WriteAllText(Path.Combine(gone, HostLauncherContract.LauncherRecord), HostLauncherContract.FormatLauncher(Environment.ProcessId, DateTime.UtcNow.AddDays(-3)));
        Directory.CreateDirectory(Path.Combine(Profiles, "not a profile!"));

        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var serving = Run(stop.Token);
        await using (var client = await LocalClient.ConnectAsync(SupervisorContract.Endpoint(Root), TimeSpan.FromSeconds(10)))
        {
            var status = SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.Status));
            Assert.NotNull(status);
            Assert.Equal(
                [("a", SupervisorHostState.Stopped, (int?)null), ("b", SupervisorHostState.Running, Environment.ProcessId), ("c", SupervisorHostState.NotRunning, null)],
                status.Hosts.Select(h => (h.Profile, h.State, h.Pid)));
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => client.CallAsync(SupervisorContract.HostStop, new { profile = "b" }));
            Assert.DoesNotContain("not handled", refused.Message, StringComparison.Ordinal);

            // A second supervisor for the same user and root leaves at once.
            Assert.Equal(0, await Run(stop.Token));
            Assert.Contains(logged, m => m.Contains("already", StringComparison.Ordinal));

            Assert.NotNull(SupervisorContract.ReadStatus(await client.CallAsync(SupervisorContract.Watch)));
            File.Delete(Path.Combine(stopped, HostLauncherContract.StopMarker));
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var changed = await client.Events.ReadAsync(wait.Token);
            Assert.Equal(SupervisorContract.Changed, changed.Name);
            var next = SupervisorContract.ReadStatus(changed.Data);
            Assert.Equal(SupervisorHostState.NotRunning, next!.Hosts.Single(h => h.Profile == "a").State);
        }
        await stop.CancelAsync();
        Assert.Equal(0, await serving.WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
