using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;
public sealed class LaunchStatusFlowTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    [Theory, InlineData(true), InlineData(false)]
    public async Task Published_status_survives_memory_eviction_and_registration_uses_only_the_exact_live_id(bool registered)
    {
        var folder = Path.Combine(f.Root, "status");
        var launcher = Launcher(Config(), statusFolder: folder, rememberFor: TimeSpan.Zero);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Permissions = "allowAll" };
        var external = Guid.NewGuid().ToString("D");
        launcher.PublishAlias("fixture", external, request, new LaunchResult(LaunchOutcome.Unconfirmed));
        var result = await launcher.LaunchAuditedAsync(request, "fixture", _ => _ => { });
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        clock.Run();
        await Task.Delay(TimeSpan.FromMilliseconds(25), clock);
        Assert.Null(launcher.ReplayAuditedAsync(request, "fixture"));
        if (!registered) { starter.Exit(starter.Pids[0]); await source.RefreshAsync(); }
        var rebuilt = Launcher(Config(), statusFolder: folder);
        var handler = LocalApi.Handler(new SessionService(source, new MachineInfo("host", "fixture", "windows", "test"), launcher: rebuilt) { Time = clock },
            null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")));
        var endpoint = LocalEndpoint.For(f.Root);
        await using var pipe = LocalServer.Start(endpoint, handler);
        await using var channel = await LocalClient.ConnectAsync(endpoint);
        await channel.HelloAsync();
        var row = await channel.ReadAsync<LaunchStatus>("launches.status", new { request = external });
        Assert.Equal("started", row.Outcome);
        Assert.Equal(Guid.Parse(result.Session!).ToString("N")[..16], row.Session);
        Assert.Equal("allowAll", row.Permissions);
        Assert.Equal(registered, row.Registered);
        Assert.Equal("unknown", (await channel.ReadAsync<LaunchStatus>("launches.status", new { request = Guid.NewGuid().ToString("D") })).Outcome);
        Assert.Single(await channel.ReadAsync<LaunchStatus[]>("launches.list", new { since = 15 }));
        Assert.Single(starter.Specs);
        Assert.Empty(screens.Typed);
    }
    // shared-launch-brief.md T2b: a fleet launch's {role, provider, digest} lands on its results ledger row and is read back after the launch.
    [Fact]
    public async Task A_launch_brief_is_recorded_on_the_results_ledger_and_read_back()
    {
        var folder = Path.Combine(f.Root, "status");
        var brief = new LaunchBriefDigest("reviewer", "ado", "sha256:" + new string('b', 64));
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Brief = brief };
        var result = await Launcher(Config(), statusFolder: folder).LaunchAsync(request, "fixture");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.False(JsonSerializer.SerializeToElement(request, ProtocolJson.Options).TryGetProperty("brief", out _));
        var service = new SessionService(source, new MachineInfo("host", "fixture", "windows", "test"), launcher: Launcher(Config(), statusFolder: folder));
        var row = Assert.IsType<LaunchStatus>(service.LaunchStatus(JsonSerializer.SerializeToElement(new { request = request.Request }), false));
        Assert.Equal(("started", brief), (row.Outcome, row.Brief));
        Assert.True(LaunchStatusLedger.Valid(row, wire: true));
    }
    // A trust follow-up settles unconfirmed and registers after its row has expired: the late started row still carries its brief.
    [Fact]
    public async Task A_late_started_outcome_after_the_unconfirmed_row_expired_keeps_its_brief()
    {
        starter.Registers = false;
        var launcher = Launcher(Config(), follow: TimeSpan.FromHours(1), statusFolder: Path.Combine(f.Root, "status"));
        var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.RequestRegistered += (_, _) => registered.TrySetResult();
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "❯ 1. Yes", "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var brief = new LaunchBriefDigest("reviewer", "ado", "sha256:" + new string('c', 64));
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Brief = brief }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        clock.Advance(LaunchStatusLedger.Retention + TimeSpan.FromMinutes(1));
        screens.Rows = CopilotReady;
        starter.Register(starter.Specs[0]);
        await source.RefreshAsync();
        await registered.Task.WaitAsync(Patience);
        Assert.Equal(("started", brief), Assert.Single(launcher.LaunchStatuses()) is var row ? (row.Outcome, row.Brief) : default);
    }
    [Fact]
    public async Task Unconfirmed_is_retained_without_claiming_registration()
    {
        starter.Registers = false;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200), statusFolder: Path.Combine(f.Root, "status"));
        var result = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Equal("unconfirmed", Assert.Single(launcher.LaunchStatuses()).Outcome);
    }
    [Fact]
    public async Task Registration_does_not_match_a_case_distinct_session_ID()
    {
        const string id = "abcdef00-0000-4000-8000-000000000000";
        f.CopilotSession(id, 900);
        f.Processes.Run(AgentKind.Copilot, 900);
        await source.RefreshAsync();
        var folder = Path.Combine(f.Root, "status");
        var request = Guid.NewGuid().ToString("D");
        new LaunchStatusLedger(folder, _ => { }).Publish(new(request, "started", id.ToUpperInvariant(), "ask", false, clock.GetUtcNow()));
        var service = new SessionService(source, new MachineInfo("host", "fixture", "windows", "test"), launcher: Launcher(Config(), statusFolder: folder));
        Assert.False(Assert.IsType<LaunchStatus>(service.LaunchStatus(JsonSerializer.SerializeToElement(new { request }), false)).Registered);
        new LaunchStatusLedger(folder, _ => { }).Publish(new(request, "unconfirmed", null, null, false, clock.GetUtcNow()) { Principal = "other" });
        service = new SessionService(source, new MachineInfo("host", "fixture", "windows", "test"), launcher: Launcher(Config(), statusFolder: folder));
        Assert.Equal("unknown", Assert.IsType<LaunchStatus>(service.LaunchStatus(JsonSerializer.SerializeToElement(new { request }), false)).Outcome);
    }
}
