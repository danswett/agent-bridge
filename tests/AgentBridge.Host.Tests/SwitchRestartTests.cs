using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// U4b: host.restart for a switch leaves only once its baseline is written, and the update observer may ask for that and nothing else;
// a session instance id is the framed hash of machine, session, pid and start.
public sealed class SwitchRestartTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    const string Machine = "0123456789abcdef0123456789abcdef", Txn = "fedcba9876543210fedcba9876543210";
    readonly string root = Directory.CreateTempSubdirectory("switch-baseline-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    // The agent-principals formula, held to a vector computed outside .NET (Python hashlib over the same framing).
    [Fact]
    public void An_instance_id_is_the_framed_hash_of_machine_session_pid_and_start()
    {
        Assert.Equal("kATvVFFBjBQO9sS8", SessionInstance.Id(Machine, "s1", 4242, 638700000000000000));
        Assert.NotEqual(SessionInstance.Id(Machine, "s1", 4242, 638700000000000000), SessionInstance.Id(Machine, "s1", 4242, 638700000000000001));
        Assert.NotEqual(SessionInstance.Id(Machine, "s1", 4242, 638700000000000000), SessionInstance.Id(Machine, "s1", 4243, 638700000000000000));
    }

    // host.restart for a switch: the baseline first, then the restart; refused or malformed, the host stays.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""", null, true)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""", "a session's process is unknown", false)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""", "io", false)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210"}}""", null, false)]
    [InlineData("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":"7"}}""", null, false)]
    [InlineData("""{"switch":true}""", null, false)]
    public async Task A_switch_restart_leaves_only_once_its_baseline_is_written(string data, string? refusal, bool leaves)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        (string, long)? asked = null;
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => restarted.TrySetResult(),
            SwitchBaseline = (t, g) => { asked = (t, g); return refusal == "io" ? throw new IOException("the disk is full") : refusal; },
        }, _ => { });
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, new AppCaller(), _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse(data);

        var call = ch.CallAsync(HostOps.Restart, body.RootElement);
        // The answer goes before the restart is called, so a success waits for it; a refusal is answered without one.
        if (leaves) { await call; await restarted.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        else
        {
            var refused = await Assert.ThrowsAsync<HostErrorException>(() => call);
            // Malformed, refused or failed, the category and its reason are one shape.
            Assert.Contains("switch-baseline-refused: " + (refusal switch
            {
                null => $"{HostOps.Restart} for a switch needs its transaction and generation",
                "io" => "the disk is full",
                _ => refusal,
            }), refused.Message);
        }

        Assert.Equal(leaves, restarted.Task.IsCompleted);
        if (refusal is not null || leaves) { Assert.Equal((Txn, 7L), asked); } else { Assert.Null(asked); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_cannot_write_a_baseline_refuses_every_switch()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => restarted.TrySetResult(),
        }, _ => { });
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, new AppCaller(), _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse("""{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""");

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Restart, body.RootElement));
        Assert.Contains("switch-baseline-refused", refused.Message);
        Assert.False(restarted.Task.IsCompleted);
    }

    sealed class AppCaller : ICallerGuard
    {
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(CallerKind.App, "fixture");
    }

    // The observer asks with the installation's root launcher image: through the real guard and pipe, it reaches the switch's
    // restart and nothing else; the same image inside an agent, another image, or a restart without a switch is refused.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("observer", true, true)]
    [InlineData("observer", false, false)]
    [InlineData("observer-in-agent", true, false)]
    [InlineData("other", true, false)]
    public async Task The_update_observer_may_ask_only_for_a_switchs_restart(string who, bool switching, bool reaches)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var observer = Path.Combine(root, "agent-bridge-hostw.exe");
        var restarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => restarted.TrySetResult(),
            SwitchBaseline = (_, _) => null,
        }, _ => { });
        PeerProcess self = new(4100, Now, who == "other" ? Path.Combine(root, "other.exe") : observer);
        IReadOnlyList<PeerProcess> chain = who == "observer-in-agent" ? [self, new(4000, Now, Path.Combine(root, "copilot.exe"))] : [self, new(3900, Now, Path.Combine(root, "explorer.exe"))];
        var guard = new CallerGuard(() => [], null, ancestryOf: _ => new ProcessAncestry(chain, true), observerImage: observer);
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, guard, _ => { }));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse(switching ? """{"switch":{"transaction":"fedcba9876543210fedcba9876543210","generation":7}}""" : "{}");

        if (reaches) { await ch.CallAsync(HostOps.Restart, body.RootElement); await restarted.Task.WaitAsync(TimeSpan.FromSeconds(30)); }
        else { await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(HostOps.Restart, body.RootElement)); }

        Assert.Equal(reaches, restarted.Task.IsCompleted);
    }

    // Nothing else: the observer cannot launch a session, stop the host, read its settings, status or roster, or list sessions.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(LaunchProtocol.Launch)]
    [InlineData(HostOps.Stop)]
    [InlineData(HostOps.Settings)]
    [InlineData(HostOps.Status)]
    [InlineData(HostOps.Subscribe)]
    [InlineData(HostOps.RosterStats)]
    [InlineData(Ops.SessionsList)]
    public async Task The_update_observer_may_do_nothing_else(string op)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var observer = Path.Combine(root, "agent-bridge-hostw.exe");
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true),
            SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new InvalidOperationException("stopped"), Restart = () => throw new InvalidOperationException("restarted"),
        }, _ => { });
        IReadOnlyList<PeerProcess> chain = [new(4100, Now, observer), new(3900, Now, Path.Combine(root, "explorer.exe"))];
        var guard = new CallerGuard(() => [], null, ancestryOf: _ => new ProcessAncestry(chain, true), observerImage: observer);
        await using var server = LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(null!, control, guard, _ => { }, audit: new AgentAuditLog(folder)));
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));
        using var body = JsonDocument.Parse("{}");

        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(op, body.RootElement));
        Assert.Contains(op == LaunchProtocol.Launch ? "untraceableCaller" : "this installation's update observer", refused.Message);
    }
}
