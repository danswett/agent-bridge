using Xunit;

namespace AgentBridge.Host.Tests;

// Eng audit slice C2: launch-stream retention (condition 3) and the day-boundary seal (conditions 2 and 7).
public sealed partial class AuditStorageBoundTests
{
    string LaunchDay(DateTimeOffset at) => Path.Combine(Audit, $"launches-{at:yyyy-MM-dd}.jsonl");
    static (AgentAuditEntry Intent, AgentAuditEntry Started) Launch(Guid session, Guid run = default)
    {
        var (id, op) = (Guid.NewGuid(), Guid.NewGuid());
        var gate = new GateAuditMetadata(1, op, run, 0, "intent", "local", "agent", op, "none", LaunchBinding: new string('a', 64));
        var intent = new AgentAuditEntry("local", id.ToString(), "agent:fixture/session", [], "session.launch", id.ToString(), "reserved", Gate: gate);
        return (intent, intent with { Target = session.ToString(), Outcome = "started", Gate = gate with { Phase = "terminal" } });
    }
    void Stop(AgentAuditLog writer)
    {
        var stop = Intent(); stop = stop with { Gate = stop.Gate! with { Run = Guid.Empty } };
        Assert.True(writer.Append(stop) && writer.Append(Terminal(stop)));
    }

    [Theory]
    [InlineData("none"), InlineData("live"), InlineData("unwired"), InlineData("unresolved"), InlineData("floor"), InlineData("accounting")]
    [InlineData("midnight"), InlineData("sealed")]
    public void An_expired_launch_day_goes_only_when_no_live_launch_needs_it_and_the_gate_floor_already_covers_it(string hold)
    {
        var old = Guid.NewGuid();
        var writer = Writer(1_000_000);
        writer.LiveSession = hold == "unwired" ? null : session => hold is "live" or "midnight" && session == old.ToString();
        var first = clock.GetUtcNow();
        var run = hold == "sealed" ? Guid.NewGuid() : Guid.Empty;
        // A sealed run's agents rows, its seal among them, retire with their day; its launch rows must not then pin the launch day.
        if (hold == "sealed") { Assert.True(writer.Append(AuditActiveRunRetentionTests.Seal(run) with { Action = "gate.start", Outcome = "prepared" })); }
        var (intent, started) = Launch(old, run);
        Assert.True(writer.Append(intent));
        // A live launch whose terminal lands after midnight keeps its intent's day too: replay needs the intent first.
        if (hold == "midnight") { clock.Advance(TimeSpan.FromDays(1)); }
        if (hold != "unresolved") { Assert.True(writer.Append(started)); }
        if (hold == "sealed") { Assert.True(writer.Append(AuditActiveRunRetentionTests.Seal(run))); }
        if (hold == "accounting")
        {
            Assert.True(writer.Append(new("local", Guid.NewGuid().ToString(), "agent:fixture/lead", ["parent"], "fleet.role.accounting", new string('b', 64), "pending")
            { RoleAuthorization = new("session.launch", "Engineering", "unknown", "builder", null, null, null) }));
        }
        if (hold != "floor") { Stop(writer); }
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromDays(31));
            var (later, laterStarted) = Launch(Guid.NewGuid());
            Assert.True(writer.Append(later) && writer.Append(laterStarted));
            if (hold == "floor") { Assert.True(writer.Append(Lookup)); } else { Stop(writer); }
        }
        Assert.Equal(hold is not ("none" or "sealed"), File.Exists(LaunchDay(first)));
        Assert.True(writer.Verify().Intact && writer.Verify(launch: true).Intact, string.Join("\n", messages));
        var (rows, complete) = GateAuditProjection.Load(Profile);
        Assert.True(complete);
        Assert.Equal(hold is not ("none" or "sealed"), rows.Any(r => r.Request == intent.Request));
        long retained = 0;
        GateAuditProjection.Load(Profile, boundary: (floor, _) => retained = floor);
        Assert.DoesNotContain("sequence-break", GateAuditProjection.Project(rows, complete, Guid.Empty, retainedThrough: retained).IncompleteReasons);
    }

    [Fact]
    public void A_crash_after_the_launches_head_let_a_day_go_finishes_the_deletion_on_the_next_append()
    {
        var writer = Writer(1_000_000);
        writer.LiveSession = _ => false;
        var first = clock.GetUtcNow();
        var (intent, started) = Launch(Guid.NewGuid());
        Assert.True(writer.Append(intent) && writer.Append(started));
        Stop(writer);
        var bytes = Array.Empty<byte>();
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromDays(31));
            var (later, laterStarted) = Launch(Guid.NewGuid());
            Assert.True(writer.Append(later) && writer.Append(laterStarted));
            if (i == 0) { bytes = File.ReadAllBytes(LaunchDay(clock.GetUtcNow())); }
            Stop(writer);
        }
        // The state between the head's commit and the delete: the newest retired day is back and the head still names it.
        var retiring = LaunchDay(first.AddDays(31));
        Assert.False(File.Exists(LaunchDay(first)) || File.Exists(retiring));
        File.WriteAllBytes(retiring, bytes);
        var headFile = Path.Combine(Audit, "launches.head");
        var head = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(headFile))!;
        head["retiringRoot"] = Path.GetFileName(retiring);
        File.WriteAllText(headFile, head.ToJsonString());
        Assert.True(writer.Verify(launch: true).Intact);
        Assert.True(writer.Append(Lookup));
        Assert.False(File.Exists(retiring));
        Assert.True(writer.Verify(launch: true).Intact, string.Join("\n", messages));
    }
}
