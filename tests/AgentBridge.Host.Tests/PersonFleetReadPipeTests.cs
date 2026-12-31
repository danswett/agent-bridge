using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// Chief ruling (A), Dec 15: the person in the local app reads fleet.list and fleet.find, read-only, with the same projection, include, paging
// and audit, so the Fleet page is built from the roster. Nobody else gains it, and it carries no write or launch right. Each case is a real pipe.
[Trait("Category", "Network")]
public sealed class PersonFleetReadPipeTests : IAsyncLifetime
{
    const string Machine = "0123456789abcdef0123456789abcdef", Node = "agent_bridge_0123456789abcdef";
    readonly string folder = Directory.CreateTempSubdirectory("ab-person-fleet-").FullName;
    readonly Callers callers = new();
    LocalServer server = null!;

    sealed class Callers : ICallerGuard
    {
        public CallerKind Kind { get; set; } = CallerKind.App;
        public Caller Classify(IProtocolChannel channel, bool fresh = false) => new(Kind, "fixture");
    }

    sealed class Roster(params FleetMachine[] machines) : IScopedFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>(machines);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot("account-a", machines));
    }

    public Task InitializeAsync()
    {
        var control = new HostControl(new HostControlOptions
        {
            Profile = "test", Folder = folder, Version = "0.1.0", Machine = new MachineInfo("test", "Test", "windows", "0.1.0"),
            Running = new HostSettingsView(true), SignIn = (_, _, _) => throw new NotSupportedException(), SignedIn = (_, _) => throw new NotSupportedException(),
            Stop = () => throw new NotSupportedException(), Restart = () => throw new NotSupportedException(),
        }, _ => { });
        var credentials = new AgentCredentials(folder, "machine", rootAlive: (_, _) => true);
        var roster = new Roster(new FleetMachine(Machine, true, [new FleetSession(Node, "Fix the build", "idle", DateTimeOffset.UtcNow.AddMinutes(-3))],
            Name: "Studio", HasRegistryRecord: true));
        var audit = new AgentAuditLog(folder);
        var handler = LocalApi.Handler(null!, control, callers, _ => { }, credentials: credentials, fleet: new FleetList(credentials, roster, audit: audit), audit: audit);
        server = LocalServer.Start(LocalEndpoint.For(folder), (channel, op, data) => handler(channel, op, data));
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await server.DisposeAsync();
        Directory.Delete(folder, true);
    }

    [Fact]
    public async Task The_person_in_the_local_app_reads_the_roster_and_nobody_else_gains_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromSeconds(10));

        foreach (var kind in new[] { CallerKind.Agent, CallerKind.HostCli, CallerKind.Other })
        {
            callers.Kind = kind;
            var refused = await Assert.ThrowsAnyAsync<Exception>(() => ch.CallAsync(FleetList.Op, new { include = "content" }));
            Assert.Contains("passed agent.hello", refused.Message);
        }

        callers.Kind = CallerKind.App;
        var list = await ch.CallAsync(FleetList.Op, new { include = "content" });
        var session = Assert.Single(list.GetProperty("sessions").EnumerateArray());
        Assert.Equal((Node, "Fix the build"), (session.GetProperty("node").GetString(), session.GetProperty("name").GetString()));
        Assert.Equal(Machine, Assert.Single(list.GetProperty("machines").EnumerateArray()).GetProperty("machine").GetString());
        // Names are a person's text: only with include content, as for an agent.
        Assert.False((await ch.CallAsync(FleetList.Op, new { })).GetProperty("sessions")[0].TryGetProperty("name", out _));
        var page = await ch.CallAsync(FleetList.Op, new { include = "content", page = new { } });
        Assert.Equal((0, 1, 1), (page.GetProperty("page").GetProperty("index").GetInt32(), page.GetProperty("page").GetProperty("count").GetInt32(),
            page.GetProperty("page").GetProperty("rows").GetInt32()));
        Assert.True((await ch.CallAsync(FleetList.FindOp, new { sessionId = Node })).TryGetProperty("result", out _));

        // Read-only: no other agent op comes with it.
        var send = await Assert.ThrowsAnyAsync<Exception>(() => ch.CallAsync(AgentBridge.Host.Lite.LiteAgentSend.Op, new { machine = Machine, session = Node, text = "hi" }));
        Assert.DoesNotContain("delivered", send.Message);
        // Not audited: a roster read writes no audit row (#10743).
        var audited = string.Concat(Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => { try { return File.ReadAllText(f); } catch (IOException) { return ""; } }));
        Assert.DoesNotContain(FleetList.PersonPrincipal, audited);
    }
}
