using System.Text.Json;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed class RosterNameResumeTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Theory]
    [InlineData(null)]
    [InlineData("Person label")]
    [InlineData("")]
    public async Task Native_capture_rename_and_same_session_resume_keep_the_host_label(string? rename)
    {
        screens.Rows = CopilotReady;
        var launcher = Launcher(Config());
        var names = new FleetNames(f.Root);
        launcher.RequestRegistered += (request, id) =>
        {
            var process = source.ProcessOf(id)!;
            Assert.True(launcher.RegisteredLaunch(request, id, process));
            Assert.False(launcher.RegisteredLaunch(Guid.NewGuid(), id, process));
            Assert.False(launcher.RegisteredLaunch(request, id, process with { StartedAt = process.StartedAt!.Value.AddSeconds(1) }));
        };
        launcher.NamedLaunch = new FleetLaunchNames(launcher, source, names, new RelayFleetRoster(), f.Root, logged.Enqueue).RunAsync;
        var result = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", FleetName = "Build api-fix (review)+1",
        }, "fixture");
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal("Build api-fix (review)+1", names.Get(result.Session!));
        if (rename is not null) { names.Rename(source, JsonSerializer.SerializeToElement(new { id = result.Session, name = rename })); }
        starter.Exit(Assert.Single(starter.Pids));
        Resumable(result.Session!, app, "A workspace title is not a fleet name");
        await source.RefreshAsync();
        names = new FleetNames(f.Root);
        var resumed = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(), Agent = "copilot", Resume = result.Session,
        }, "fixture");
        Assert.True(resumed.Outcome == LaunchOutcome.Started, resumed.Reason);
        Assert.Equal(result.Session, resumed.Session);
        JsonElement record = default;
        await new FleetPublisher(source, "fixture", names.Get, clock).PublishAsync((r, _) => { record = r; return Task.CompletedTask; });
        var row = Assert.Single(record.GetProperty("sessions").EnumerateArray());
        Assert.Equal(rename is "" ? null : rename ?? "Build api-fix (review)+1",
            row.TryGetProperty("name", out var name) ? name.GetString() : null);
    }

    [Fact]
    public async Task Transcript_confirmed_late_registration_keeps_its_initial_name()
    {
        screens.Rows = [];
        var launcher = Launcher(Config(), readyWait: TimeSpan.FromMilliseconds(50));
        var names = new FleetNames(f.Root);
        launcher.NamedLaunch = new FleetLaunchNames(launcher, source, names, new RelayFleetRoster(), f.Root, logged.Enqueue).RunAsync;
        var result = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", FleetName = "Build api",
        }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.NotNull(launcher.HeldForReply(result.Session!));
        // An Unconfirmed launch keeps its name claim and binds it when a later pass sees the registered process (FleetLaunchNames,
        // LaunchService.Noted), which can trail the 50 ms ReadyWait on a slow runner (#7479). Bounded: a bind that never comes fails.
        await WaitAsync(async () => { await source.RefreshAsync(); return names.Get(result.Session!) is not null; });
        Assert.Equal("Build api", names.Get(result.Session!));
        Fixture.Append(Path.Combine(f.CopilotHome, "session-state", result.Session!, "events.jsonl"),
            Copilot.User("A person typed this", 1).Replace(Copilot.At(1), DateTimeOffset.UtcNow.ToString("O")));
        // Confirmed by its transcript; its window was never seen ready, so the first reply still settles (c1ed40b3).
        Assert.Equal(FirstReplyWords.StillStarting("Copilot", false), launcher.HeldForReply(result.Session!));
        Assert.Equal("Build api", names.Get(result.Session!));
        starter.Exit(Assert.Single(starter.Pids));
    }

    [Fact]
    public async Task A_native_registration_from_an_unrelated_process_does_not_capture_a_name()
    {
        starter.Registers = false;
        screens.Rows = CopilotReady;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(50));
        var names = new FleetNames(f.Root);
        var observed = 0;
        launcher.RequestObserved += (_, _) => Interlocked.Increment(ref observed);
        launcher.NamedLaunch = new FleetLaunchNames(launcher, source, names, new RelayFleetRoster(), f.Root, logged.Enqueue).RunAsync;
        var result = await launcher.LaunchAsync(new LaunchRequest
        {
            Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", FleetName = "Build api",
        }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Null(names.Get(result.Session!));
        starter.Register(Assert.Single(starter.Specs));
        await WaitAsync(async () =>
        {
            await source.RefreshAsync();
            return names.Get(result.Session!) is not null || logged.Any(line => line.Contains("not saved", StringComparison.Ordinal));
        });
        Assert.Null(names.Get(result.Session!));
        Assert.Equal(0, Volatile.Read(ref observed));
        starter.Exit(Assert.Single(starter.Pids));
    }
}
