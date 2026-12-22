using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #7041 A2: each head stores its own stream's fault; the profile answer still combines both streams.
public sealed class AuditStreamFaultTests : IDisposable
{
    readonly string profile = Path.Combine(Path.GetTempPath(), "audit-streams-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    readonly Guid run = Guid.NewGuid();
    string Folder => Path.Combine(profile, "audit");
    public void Dispose() { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }

    bool Append(bool launch)
    {
        var id = Guid.NewGuid();
        var log = new AgentAuditLog(profile, clock, _ => { });
        return launch
            ? log.Append(new AgentAuditEntry("local", id.ToString(), "person:local", [], "session.launch", id.ToString(), "accepted"))
            : log.Append(new AgentAuditEntry("local", id.ToString(), "person:local", [], "session.stop", id.ToString(), "reserved",
                Gate: new GateAuditMetadata(1, id, run, 0, "intent", "local", "person-client", id, "none")));
    }
    string Stored(bool launch) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, launch ? "launches.head" : "agents.head")))!["fault"]!.GetValue<string>();
    string Fault(bool launch) => AgentAuditLog.Continuity(profile, launch, _ => { });

    [Theory]
    [InlineData(true), InlineData(false)]
    public void A_torn_stream_marks_only_its_own_head_and_the_profile_stays_incomplete(bool tornLaunches)
    {
        Assert.True(Append(false));
        Assert.True(Append(true));
        var torn = Directory.GetFiles(Folder, (tornLaunches ? "launches" : "agents") + "-*.jsonl").Order().Last();
        File.AppendAllText(torn, "{\"gate\":");
        Assert.True(Append(!tornLaunches));
        Assert.True(Append(tornLaunches));
        Assert.Equal("none", Stored(!tornLaunches));
        Assert.Equal("none", Fault(!tornLaunches));
        Assert.Equal("audit-incomplete", Stored(tornLaunches));
        Assert.Equal("audit-incomplete", Fault(tornLaunches));
        Assert.Contains("audit-incomplete", GateAuditProjection.Read(profile, run).IncompleteReasons);
    }

    // A break in either stream holds agents retention, including a launches break its head has not stored yet.
    [Theory]
    [InlineData(true), InlineData(false)]
    public void A_coverage_break_in_either_stream_holds_retention(bool brokenLaunches)
    {
        for (var i = 0; i < 3; i++) { Assert.True(Append(false)); Assert.True(Append(true)); }
        // A middle row, so the head's root and tail hashes still match and only the chain shows the break.
        var broken = Directory.GetFiles(Folder, (brokenLaunches ? "launches" : "agents") + "-*.jsonl").Order().Last();
        var rows = File.ReadAllText(broken).Split('\n');
        rows[^3] = rows[^3].Replace("person:local", "person:other");
        File.WriteAllText(broken, string.Join('\n', rows));
        Assert.Equal("coverage-break", Fault(brokenLaunches));
        if (brokenLaunches) { Assert.Equal("none", Stored(true)); }
        var lines = new List<string>();
        var id = Guid.NewGuid();
        Assert.True(new AgentAuditLog(profile, clock, lines.Add).Append(new AgentAuditEntry("local", id.ToString(), "person:local", [], "session.stop",
            id.ToString(), "reserved", Gate: new GateAuditMetadata(1, id, run, 0, "intent", "local", "person-client", id, "none"))));
        Assert.Contains("agent audit retention skipped: coverage-break or unverifiable chain", lines);
    }
}
