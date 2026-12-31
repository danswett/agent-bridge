using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Transport;
using Xunit;

// U4 N3b: one switch's processes are asked over the profile's pipe, started as a switch's root alias, and found in its slot.
public sealed class ObserverHostsTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("observer-hosts-").FullName;
    static readonly DateTimeOffset T = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly UpdateTransaction.Record Record = new(Txn, 3, UpdateTransaction.Phase.PendingHealth, "0.2.0", Next, null,
        new(100, 200, 101, 201), T.AddMinutes(1));
    static string Exe(string name) => name + (OperatingSystem.IsWindows() ? ".exe" : "");

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void The_root_alias_starts_as_the_logon_task_does_marked_for_a_switch()
    {
        var info = ObserverHosts.RootAliasStart(root, "work");

        Assert.Equal(Path.Combine(root, Exe("agent-bridge-hostw")), info.FileName);
        Assert.Equal(["serve", "--profile", "work"], info.ArgumentList);
        Assert.Equal("switch", info.Environment[HostLauncherContract.StableEntryVariable]);
        Assert.Equal((false, true, root), (info.UseShellExecute, info.CreateNoWindow, info.WorkingDirectory));
    }

    // #10181 C2: a host is never started with a profiler or startup hook inherited from the caller's environment.
    [Fact]
    public void The_root_alias_starts_without_profiler_or_startup_hook_variables()
    {
        string[] keys = ["CORECLR_ENABLE_PROFILING", "COR_PROFILER", "COMPlus_ab10181", "DOTNET_STARTUP_HOOKS", "DOTNET_PROFILER_PATH"];
        try
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, "1");
            var info = ObserverHosts.RootAliasStart(root, "p");

            Assert.All(keys, key => Assert.False(info.Environment.ContainsKey(key), key));
            Assert.Equal("switch", info.Environment[HostLauncherContract.StableEntryVariable]);
        }
        finally
        {
            foreach (var key in keys) Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Fact]
    public void A_switchs_hosts_find_its_slots_pair_and_start_its_root_alias()
    {
        var slot = Path.Combine(root, Next.Slot.RelativePath);
        var install = new InstallProcesses(root, () => [300], _ =>
            [new(300, T.AddMinutes(2), Path.Combine(slot, Exe("agent-bridge-host"))), new(301, T.AddMinutes(1), Path.Combine(slot, Exe("agent-bridge-hostw")))]);
        ProcessStartInfo? started = null;
        var hosts = new ObserverHosts(root, root, "work", install, info => started = info).For(Record);

        Assert.Equal(new UpdateTransaction.Pair(300, T.AddMinutes(2).UtcTicks, 301, T.AddMinutes(1).UtcTicks), hosts.NewPair());
        hosts.StartRootAlias();
        Assert.Equal(Path.Combine(root, Exe("agent-bridge-hostw")), started!.FileName);
        Assert.Equal("switch", started.Environment[HostLauncherContract.StableEntryVariable]);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_old_host_is_asked_for_a_restart_naming_the_switch(bool refuses)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        (string Op, string Body)? asked = null;
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), (_, op, data) =>
        {
            asked = (op, data.GetRawText());
            return refuses ? throw new InvalidOperationException("switch-baseline-refused: a session's process is unknown") : Task.FromResult<object?>(new { restarting = true });
        }, _ => { });

        var ask = ObserverHosts.AskSwitchAsync(folder, Record, TimeSpan.FromSeconds(5), DateTimeOffset.UtcNow.AddMinutes(1), TimeProvider.System, CancellationToken.None);
        if (refuses) { Assert.Contains("switch-baseline-refused", (await Assert.ThrowsAsync<HostErrorException>(() => ask)).Message); }
        else { await ask; }

        Assert.Equal(HostOps.Restart, asked!.Value.Op);
        using var body = JsonDocument.Parse(asked.Value.Body);
        Assert.Equal((Txn, 3L), (body.RootElement.GetProperty("switch").GetProperty("transaction").GetString(), body.RootElement.GetProperty("switch").GetProperty("generation").GetInt64()));
    }

    // Past the switch's cutoff the old host is never asked: recovery owns the switch by then.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Past_the_cutoff_the_old_host_is_not_asked()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var asked = false;
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), (_, _, _) => { asked = true; return Task.FromResult<object?>(new { }); }, _ => { });

        await Assert.ThrowsAsync<TimeoutException>(() =>
            ObserverHosts.AskSwitchAsync(folder, Record, TimeSpan.FromSeconds(5), DateTimeOffset.UtcNow.AddSeconds(-1), TimeProvider.System, CancellationToken.None));
        await Task.Delay(200);
        Assert.False(asked);
    }

    sealed class Channel : IAsyncDisposable { public ValueTask DisposeAsync() => ValueTask.CompletedTask; }

    // A connect that takes the clock past the cutoff: nothing is sent, and it is a timeout.
    [Fact]
    public async Task A_connect_that_ends_past_the_cutoff_sends_nothing()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T);
        var sent = false;

        await Assert.ThrowsAsync<TimeoutException>(() => ObserverHosts.AskAsync(
            _ => { time.Advance(TimeSpan.FromSeconds(30)); return Task.FromResult(new Channel()); },
            (_, _, _) => { sent = true; return Task.CompletedTask; }, Record, T.AddSeconds(20), time, CancellationToken.None));
        Assert.False(sent);
    }

    // An answer still awaited when the cutoff passes: a timeout (the exit step's failed ask), never a cancellation that
    // would escape it.
    [Fact]
    public async Task An_answer_outstanding_at_the_cutoff_is_a_timeout()
    {
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = ObserverHosts.AskAsync(_ => Task.FromResult(new Channel()),
            async (_, _, c) => { waiting.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, c); }, Record, T.AddSeconds(20), time, CancellationToken.None);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        time.Advance(TimeSpan.FromSeconds(21));

        Assert.Same(ask, await Task.WhenAny(ask, Task.Delay(TimeSpan.FromSeconds(10))));
        await Assert.ThrowsAsync<TimeoutException>(() => ask);
    }

    [Fact]
    public async Task The_callers_own_cancellation_still_cancels()
    {
        using var caller = new CancellationTokenSource();
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ask = ObserverHosts.AskAsync(_ => Task.FromResult(new Channel()),
            async (_, _, c) => { waiting.TrySetResult(); await Task.Delay(Timeout.InfiniteTimeSpan, c); }, Record, T.AddSeconds(20),
            new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T), caller.Token);
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        caller.Cancel();

        Assert.Same(ask, await Task.WhenAny(ask, Task.Delay(TimeSpan.FromSeconds(10))));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ask);
    }
}

