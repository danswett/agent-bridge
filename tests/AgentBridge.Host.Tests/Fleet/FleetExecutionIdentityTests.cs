using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster cut 7 (#6122): under rosterExecutionIdentityV1 each row carries its agent kind and the host's version, never guessed;
// the relay takes only the closed kinds and bounded printable versions. Off, nothing new is published.
public sealed class FleetExecutionIdentityTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];
    string? hostVersion = "0.1.13500", cli;

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    JsonElement Row(int i = 0) => sent[^1].GetProperty("sessions")[i];

    FleetPublisher Publisher() => new(source, "machine", time: time,
        health: at => new MachineHealth(hostVersion is null ? null : new HealthObservation(hostVersion, at), null), cliVersion: (_, _) => cli);

    Task<bool> Publish(bool on) => Publisher().PublishAsync(Put, force: true, relaySupportsHealth: true, relaySupportsExecutionIdentity: on);

    [Fact]
    public async Task Each_row_carries_its_agent_kind_and_the_hosts_version_only_when_the_relay_takes_them()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2) with { Agent = AgentKind.Claude }];
        Assert.True(await Publish(on: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToList();
        Assert.Equal(["claude", "copilot"], rows.Select(r => r.GetProperty("agentKind").GetString()).Order());
        Assert.All(rows, r => Assert.Equal("0.1.13500", r.GetProperty("hostVersion").GetString()));
        Assert.False(Row(0).TryGetProperty("cliVersion", out _));                       // not known yet (cut 7b): absent, never guessed

        Assert.True(await Publish(on: false));
        Assert.False(Row(0).TryGetProperty("agentKind", out _));
        Assert.False(Row(0).TryGetProperty("hostVersion", out _));

        hostVersion = "0.1.\u00e9";                                                    // not printable ASCII: not known
        Assert.True(await Publish(on: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("hostVersion", out _)));
        Assert.True(Row(0).TryGetProperty("agentKind", out _));
    }

    [Fact]
    public async Task One_publication_reads_machine_health_once_for_the_rows_and_the_record()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var reads = 0;
        var versions = new Queue<string>(["0.1.13500", "0.1.13501"]);
        var publisher = new FleetPublisher(source, "machine", time: time,
            health: at => { reads++; return new MachineHealth(new HealthObservation(versions.Dequeue(), at), null); });
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsHealth: true, relaySupportsExecutionIdentity: true));
        Assert.Equal(1, reads);
        Assert.Equal("0.1.13500", Row(0).GetProperty("hostVersion").GetString());
    }

    [Fact]
    public void The_relay_takes_the_closed_kinds_and_bounded_printable_versions_only()
    {
        static JsonElement R(object row) => JsonSerializer.SerializeToElement(row);
        Assert.True(RosterExecutionIdentity.ValidRow(R(new { agentKind = "codex", cliVersion = "1.0.2", hostVersion = "0.1.1" })));
        Assert.True(RosterExecutionIdentity.ValidRow(R(new { agentKind = "unknown" })));
        Assert.True(RosterExecutionIdentity.ValidRow(R(new { id = "x" })));
        Assert.False(RosterExecutionIdentity.ValidRow(R(new { agentKind = "Copilot" })));
        Assert.False(RosterExecutionIdentity.ValidRow(R(new { agentKind = 1 })));
        Assert.False(RosterExecutionIdentity.ValidRow(R(new { cliVersion = "" })));
        Assert.False(RosterExecutionIdentity.ValidRow(R(new { hostVersion = new string('1', RosterExecutionIdentity.MaxVersion + 1) })));
        Assert.False(RosterExecutionIdentity.ValidRow(R(new { hostVersion = "0.1\n" })));
        Assert.Equal("unknown", RosterExecutionIdentity.KindOf(AgentKind.Unknown));
        Assert.Contains(RosterFieldCatalog.Fields, f => f.Name == "cliVersion" && f.Group.Capability == RosterExecutionIdentity.RelayCapability);
    }
    // Cut 7b: a Copilot row carries its CLI's version; other agents have no producer, and an unusable version is left out.
    [Fact]
    public async Task A_copilot_row_carries_its_cli_version_and_no_other_agent_does()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2) with { Agent = AgentKind.Claude }];
        source.Binding = _ => new SessionProcess(10, time.GetUtcNow());
        cli = "1.0.75";
        Assert.True(await Publish(on: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToList();
        Assert.Equal("1.0.75", rows.Single(r => r.GetProperty("agentKind").GetString() == "copilot").GetProperty("cliVersion").GetString());
        Assert.False(rows.Single(r => r.GetProperty("agentKind").GetString() == "claude").TryGetProperty("cliVersion", out _));
        Assert.True(await Publish(on: false));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("cliVersion", out _)));
        cli = new string('1', RosterExecutionIdentity.MaxVersion + 1);
        Assert.True(await Publish(on: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("cliVersion", out _)));
    }
    [Fact]
    public void The_cli_version_is_this_executions_read_once_per_binding_and_retried_while_unknown()
    {
        var reads = new List<string>();
        (string, DateTimeOffset)? start = null;
        var home = Path.Combine(Path.GetTempPath(), "copilot-home");
        var versions = new FleetCliVersions(home, time, path => { reads.Add(path); return start; });
        var began = time.GetUtcNow();
        var first = new SessionProcess(10, began);
        Assert.Null(versions.Of("s1", first));                                          // no transcript yet
        start = ("1.0.75", began.AddSeconds(3));
        Assert.Null(versions.Of("s1", first));                                          // unknown is kept a while
        time.Advance(FleetCliVersions.RetryUnknown);
        Assert.Equal("1.0.75", versions.Of("s1", first));
        Assert.Equal("1.0.75", versions.Of("s1", first));
        Assert.Equal(2, reads.Count);
        Assert.Equal(Path.Combine(home, "session-state", "s1", "events.jsonl"), reads[0]);

        // Resumed by a later process: the transcript's start is an earlier execution's, so the version is unknown.
        Assert.Null(versions.Of("s1", new SessionProcess(11, began + FleetCliVersions.StartSkew + TimeSpan.FromSeconds(4))));
        Assert.Equal(3, reads.Count);
        Assert.Null(versions.Of("..", first));
        Assert.Null(versions.Of("a/b", first));
        Assert.Null(versions.Of("s2", null));
        Assert.Null(new FleetCliVersions(null, time, _ => start).Of("s1", first));
        Assert.Equal(3, reads.Count);
    }

    [Fact]
    public void Only_a_session_start_object_with_a_plain_version_and_its_time_is_read()
    {
        var file = Path.Combine(Path.GetTempPath(), "cli-" + Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            (string, DateTimeOffset)? Read(string first) { File.WriteAllText(file, first + "\n{\"type\":\"user.message\"}\n"); return FleetCliVersions.Start(file); }
            Assert.Equal(("1.0.75", new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero)),
                Read("{\"type\":\"session.start\",\"timestamp\":\"2026-12-14T09:00:00Z\",\"data\":{\"copilotVersion\":\"1.0.75\"}}"));
            Assert.Null(Read("[]"));
            Assert.Null(Read("\"x\""));
            Assert.Null(Read("{\"type\":\"session.resume\",\"timestamp\":\"2026-12-14T09:00:00Z\",\"data\":{\"copilotVersion\":\"1.0.75\"}}"));
            Assert.Null(Read("{\"type\":\"session.start\",\"data\":{\"copilotVersion\":\"1.0.75\"}}"));
            Assert.Null(Read("{\"type\":\"session.start\",\"timestamp\":\"2026-12-14T09:00:00Z\",\"data\":{\"copilotVersion\":\"1 0\"}}"));
            Assert.Null(Read("not json"));
            Assert.Null(FleetCliVersions.Start(file + ".missing"));
        }
        finally { File.Delete(file); }
    }
}