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
    // #9570: every fact of a launch keeps the account it was accepted under: past row retention, and under another caller's alias.
    [Fact]
    public async Task A_launch_keeps_its_accepted_account_after_a_sign_in_and_past_retention()
    {
        var account = "account-b";
        var launcher = Launcher(Config(), statusFolder: Path.Combine(f.Root, "status"));
        launcher.StatusAccount = () => account;
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App" };
        // Signed in to B before the first fact: the caller's verified account A is the one kept.
        var first = Guid.NewGuid().ToString("D");
        launcher.PublishAlias("fixture", first, request, new LaunchResult(LaunchOutcome.Unconfirmed), "account-a");
        var result = await launcher.LaunchAsync(request, "fixture");
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.All(launcher.LaunchStatuses(), r => Assert.Equal("account-a", r.Account));
        var other = Guid.NewGuid().ToString("D");
        launcher.PublishAlias("agent:other", other, request, result);
        Assert.Equal("account-a", launcher.LaunchStatuses().Single(r => r.Request == other).Account);
        clock.Advance(LaunchStatusLedger.Retention + TimeSpan.FromMinutes(1));
        var late = Guid.NewGuid().ToString("D");
        launcher.PublishAlias("fixture", late, request, result);
        Assert.Equal("account-a", launcher.LaunchStatuses().Single(r => r.Request == late).Account);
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
