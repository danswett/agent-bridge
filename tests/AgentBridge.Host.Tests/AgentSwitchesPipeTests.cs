using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// host.agents.switches (Phase 1, #6382): the person in the local app sets this machine's agent switches as manage.agents.set does from
// another device; any other caller is refused and nothing is written. Each case serves a real pipe.
[Trait("Category", "Network")]
public sealed class AgentSwitchesPipeTests : IAsyncLifetime
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-agent-switches-").FullName;
    readonly Callers callers = new();
    LocalServer server = null!;
    string Config => Path.Combine(folder, HostSettings.FileName);

    sealed class Callers : ICallerGuard
    {
        public CallerKind Kind { get; set; } = CallerKind.App;
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(Kind, "fixture");
    }

    public Task InitializeAsync()
    {
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true), SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => throw new NotSupportedException(),
        }, _ => { });
        var handler = LocalApi.Handler(null!, control, callers, _ => { }, credentials: new AgentCredentials(folder, "machine", rootAlive: (_, _) => true), audit: new AgentAuditLog(folder));
        server = LocalServer.Start(LocalEndpoint.For(folder), (channel, op, data) => handler(channel, op, data));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task The_person_in_the_local_app_sets_the_switches_and_nobody_else_can()
    {
        File.WriteAllText(Config, JsonSerializer.Serialize(new { version = HostSettings.Version, agents = new { enabled = false, limits = new { launchesPerOriginPerHour = 3, launchesPerMachinePerHour = 10, liveAgentLaunched = 6, agentLaunchedIdleHours = 2 } } }));
        var args = JsonDocument.Parse("""{"enabled":true,"launch":true,"allowAllLaunch":true,"endWhenIdle":false,"chiefRole":"chief"}""").RootElement;
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));

        foreach (var kind in new[] { CallerKind.Agent, CallerKind.HostCli, CallerKind.Other })
        {
            callers.Kind = kind;
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => ch.CallAsync(HostOps.AgentSwitches, new { args }));
            Assert.Contains("person-only", refused.Message);
            var seat = JsonDocument.Parse($$"""{"chiefRole":"chief","chiefSession":"{{Guid.NewGuid()}}"}""").RootElement;
            Assert.Contains("person-only", (await Assert.ThrowsAnyAsync<Exception>(() => ch.CallAsync(HostOps.AgentSwitches, new { args = seat }))).Message);
        }
        // #10503: the Chief can end any session of the account, so no agent may name itself Chief: only the person sets chiefRole.
        Assert.True(HostSettings.Load(folder).Settings.Agents is { Enabled: false, ChiefRole: null });
        Assert.Equal((null, true), ChiefSeat.Read(folder));

        callers.Kind = CallerKind.App;
        var done = await ch.CallAsync(HostOps.AgentSwitches, new { args });
        Assert.Equal("done", done.GetProperty("outcome").GetString());
        var (settings, problem) = HostSettings.Load(folder);
        Assert.Null(problem);
        Assert.True(settings.Agents is { Enabled: true, LaunchEnabled: true, ChiefRole: "chief", EndWhenIdleEnabled: false });
        Assert.True(settings.Agents.InboundLocal.Launch!.AllowAllLaunch);
        Assert.Equal("unchanged", (await ch.CallAsync(HostOps.AgentSwitches, new { args })).GetProperty("outcome").GetString());

        // A catalog needs its hash in the args, as from another device; without it nothing is written.
        var unbound = await ch.CallAsync(HostOps.AgentSwitches, new { args, roles = """{"chief":{"kind":"lead","models":[{"model":"m"}]}}""" });
        Assert.Equal(("refused", ManageReason.BadArgs), (unbound.GetProperty("outcome").GetString(), unbound.GetProperty("reason").GetString()));
    }
}
