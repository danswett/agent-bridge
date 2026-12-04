using System.Text.Json.Nodes;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed class SessionRosterRestartResumeTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Theory]
    [InlineData(AgentKind.Copilot)]
    [InlineData(AgentKind.Claude)]
    [InlineData(AgentKind.Codex)]
    public async Task A_fresh_host_rediscovers_the_same_live_binding_and_publishes_the_same_node_before_start_returns(AgentKind agent)
    {
        const string id = "88888888-8888-4888-8888-888888888888";
        const int pid = 700;
        if (agent == AgentKind.Copilot) { f.CopilotSession(id, pid); }
        else if (agent == AgentKind.Claude) { f.ClaudeRegistration(id, pid, null); }
        else { f.CodexRegistration(id, pid, null); }
        f.Processes.Run(agent, pid);
        var options = f.Options(stateFile: Path.Combine(f.Root, "restart-state.json"));
        SessionProcess? binding = null;
        for (var run = 0; run < 2; run++)
        {
            await using var source = new SessionSource(options, f.Processes, f.Time, hostId: "host-id");
            var startupThread = Environment.CurrentManagedThreadId;
            // A zero-delay background pass must not mask removal of StartAsync's eager discovery.
            f.Processes.Queried = _ =>
            {
                if (Environment.CurrentManagedThreadId != startupThread)
                { throw new InvalidOperationException("Background discovery is not released yet."); }
            };
            try
            {
                await source.StartAsync().WaitAsync(Patience);
                Assert.Equal(id, Assert.Single(source.Snapshot()).Id);
            }
            finally { f.Processes.Queried = null; }
            var live = Assert.IsType<SessionProcess>(source.ProcessOf(id));
            Assert.Equal(new SessionProcess(pid, Fixture.T0.AddHours(-1)), live);
            if (run == 0) { binding = live; }
            else { Assert.Equal(binding, live); }
            var publisher = new FleetPublisher(source, new string('a', 32), time: f.Time);
            Assert.True(await publisher.PublishAsync((payload, _) =>
            {
                var row = Assert.Single(payload.GetProperty("sessions").EnumerateArray());
                Assert.Equal("8888888888884888", row.GetProperty("id").GetString());
                Assert.Equal("agent_bridge_8888888888884888", row.GetProperty("node").GetString());
                Assert.Equal(id, row.GetProperty("sessionId").GetString());
                return Task.CompletedTask;
            }, relaySupportsSessionId: true));

            f.Processes.Exit(agent, pid);
            f.Processes.Unreadable(agent);
            await source.RefreshAsync();
            Assert.Contains(agent, Assert.IsType<DiscoveryHeld>(source.Held).Agents);
            Assert.Equal(binding, source.ProcessOf(id));
            Assert.Equal(id, Assert.Single(source.Snapshot()).Id);
            f.Processes.Unreadable(agent, false);
            f.Processes.Run(agent, pid);
        }
        var remembered = Assert.Single(JsonNode.Parse(File.ReadAllText(options.StateFile!))!["sessions"]!.AsArray());
        Assert.NotNull(remembered);
        Assert.Equal(id, remembered["id"]!.GetValue<string>());
        Assert.Equal(agent.ToString().ToLowerInvariant(), remembered["agent"]!.GetValue<string>());
        Assert.Equal(pid, remembered["pid"]!.GetValue<int>());
        Assert.Equal(Fixture.T0.AddHours(-1), remembered["processStartedAt"]!.GetValue<DateTimeOffset>());
        var registration = agent switch
        {
            AgentKind.Copilot => Path.Combine(f.CopilotHome, "session-state", id, $"inuse.{pid}.lock"),
            AgentKind.Claude => Path.Combine(f.ClaudeRegistrations, id + ".json"),
            _ => Path.Combine(f.CodexRegistrations, id + ".json"),
        };
        File.Delete(registration);
        f.Processes.Unreadable(agent);
        await using var heldFresh = new SessionSource(options, f.Processes, f.Time, hostId: "host-id");
        await heldFresh.StartAsync().WaitAsync(Patience);
        Assert.Contains(agent, Assert.IsType<DiscoveryHeld>(heldFresh.Held).Agents);
        Assert.Empty(heldFresh.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_undated_Claude_successor_prevents_duplicate_resume_even_after_a_host_restart(bool restart)
    {
        const string Id = "88888888-8888-4888-8888-888888888888";
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        ClaudeResumable(Id, app, "Resumed work");
        f.ClaudeRegistration(Id, 700, null);
        f.Processes.Run(AgentKind.Claude, 700, "claude.exe");
        var options = f.Options(stateFile: Path.Combine(f.Root, "sessions-listed.json"));
        var roster = new SessionSource(options, f.Processes, f.Time, hostId: "host-id");
        try
        {
            await roster.RefreshAsync();
            Assert.Equal(700, roster.Get(Id)!.ProcessId);
            var path = Path.Combine(f.ClaudeRegistrations, Id + ".json");
            var registration = JsonNode.Parse(File.ReadAllText(path))!;
            registration["Ended"] = true;
            File.WriteAllText(path, registration.ToJsonString());
            f.Processes.Exit(AgentKind.Claude, 700);
            f.Processes.RunUndated(AgentKind.Claude, 701, "claude.exe");
            f.ClaudeSessionFile(701, Id, Fixture.T0.AddMinutes(5));
            if (restart)
            {
                await roster.DisposeAsync();
                roster = new SessionSource(options, f.Processes, f.Time, hostId: "host-id");
            }
            await roster.RefreshAsync();
            Assert.Contains(AgentKind.Claude, Assert.IsType<DiscoveryHeld>(roster.Held).Agents);
            starter.Throws = new InvalidOperationException("A duplicate resume must never reach the starter.");
            var launcher = Launcher(Config(), discovery: roster);
            var result = await launcher.LaunchAsync(new LaunchRequest
            {
                Request = Guid.NewGuid().ToString(), Resume = Id,
            }, "phone").WaitAsync(Patience);
            Assert.Equal(LaunchOutcome.Busy, result.Outcome);
            Assert.Empty(starter.Specs);
            Assert.DoesNotContain((await launcher.OptionsAsync()).Resumable, s => s.Id == Id);
            f.Processes.Exit(AgentKind.Claude, 701);
            await roster.RefreshAsync();
            Assert.Null(roster.Held);
            Assert.Contains((await launcher.OptionsAsync()).Resumable, s => s.Id == Id);
        }
        finally { await roster.DisposeAsync(); }
    }
}
