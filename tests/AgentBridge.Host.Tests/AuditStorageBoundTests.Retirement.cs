using AgentBridge.Host.Fleet.Grants;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed partial class AuditStorageBoundTests
{
    [Fact]
    public void Reservations_advance_locally_and_rescan_after_another_writer()
    {
        var writer = Writer(32000); var intent = Intent();
        Assert.True(writer.Append(intent));
        Assert.True(writer.Append(Terminal(intent)));
        Assert.Equal(1, writer.ReservationScans);
        Assert.True(Writer(32000).Append(Intent()));
        Assert.True(writer.Append(Optional()));
        Assert.Equal(2, writer.ReservationScans);
    }

    [Fact]
    public void Compatible_outcome_casing_does_not_block_completion()
    {
        var intent = Intent(); Assert.True(Writer(16000).Append(intent));
        PublishRow(row =>
        {
            row["Outcome"] = row["outcome"]!.DeepClone(); row.Remove("outcome");
        });
        Assert.True(Writer(16000).Verify().Intact);
        Assert.True(Writer(16000).Append(Terminal(intent)));
    }

    [Fact]
    public void An_unconfirmed_terminal_spends_only_its_own_reservation_at_an_exact_budget()
    {
        var intent = Intent(); Assert.True(Writer(32000).Append(intent));
        var row = Encoding.UTF8.GetByteCount(File.ReadAllLines(Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl")))[1]);
        var budget = Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length) + row * 2 + 4096;
        Assert.True(Writer(budget).Append(Terminal(intent, "unconfirmed")), string.Join("\n", messages));
        Assert.True(Writer(budget).Append(Terminal(intent)));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_durable_intent_whose_write_failed_still_reserves_its_terminal(bool failedWriter)
    {
        var cached = Writer(16000); Assert.True(cached.Append(Lookup));
        var fail = true;
        var failed = new AgentAuditLog(Profile, clock, messages.Add, 16000) { DeviceKey = key, OpenAppendStream = (f, o) => fail ? new FlushFails(f, o) : new FileStream(f, o) };
        var intent = Intent(); Assert.False(failed.Append(intent));
        fail = false;
        var writer = failedWriter ? failed : cached;
        for (var i = 0; i < 200 && writer.Append(Lookup); i++) { }
        Assert.True(writer.Append(Terminal(intent)), string.Join("\n", messages));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Quota_pressure_refuses_admission_instead_of_retiring_evidence_a_grant_needs(bool olderGatedDay)
    {
        const string device = "0123456789abcdef0123456789abcdef";
        GrantScope scope = new([device], ["repo"], ["copilot"], ["small"], ["default"], ["medium"], ["default"], ["ask"]);
        Assert.Null(AuditRotationTests.Rotate(Writer(32000), key));
        if (olderGatedDay) { var stop = Intent(); stop = stop with { Gate = stop.Gate! with { Run = Guid.Empty } }; Assert.True(Writer(32000).Append(stop)); Assert.True(Writer(32000).Append(Terminal(stop))); clock.Advance(TimeSpan.FromDays(1)); }
        clock.Advance(TimeSpan.FromHours(23));
        var now = clock.GetUtcNow();
        GrantDocument grant = new(1, Guid.NewGuid(), "123", new("123", device, "AQ", now, new('a', 64)), new(device, "default"),
            [new("123", device, Guid.NewGuid().ToString(), "AAAAAAAAAAAAAAAAAAAAAA", new(42, now))], ["launch", "stop"], scope, new(3, 10, 6), now, 1, Roles: [], StopTargets: []);
        Assert.True(new GrantStore(Profile, key, Writer(32000), scope, clock).Issue(grant).Usable);
        clock.Advance(TimeSpan.FromHours(2));
        var budget = Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length) + 1500;
        var refused = false;
        // Lookups are optional and compact away, so fill with retained rows.
        for (var i = 0; i < 50 && !refused; i++) { refused = !Writer(budget).Append(new("local", "request", "person:local", [], "push", "profile", "pushed")); }
        Assert.True(refused);
        Assert.Equal(GrantStoreProblem.None, new GrantStore(Profile, key, Writer(budget), scope, clock).TryGetUsable(grant.Id, 1).Problem);
    }

    [Fact]
    public void A_first_grant_under_quota_pressure_cannot_retire_the_gated_history_it_needs()
    {
        const string device = "0123456789abcdef0123456789abcdef";
        GrantScope scope = new([device], ["repo"], ["copilot"], ["small"], ["default"], ["medium"], ["default"], ["ask"]);
        Assert.Null(AuditRotationTests.Rotate(Writer(64000), key));
        for (var i = 0; i < 30; i++) { var stop = Intent(); stop = stop with { Gate = stop.Gate! with { Run = Guid.Empty } }; Assert.True(Writer(64000).Append(stop)); Assert.True(Writer(64000).Append(Terminal(stop))); }
        var older = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        clock.Advance(TimeSpan.FromDays(1));
        var now = clock.GetUtcNow();
        GrantDocument grant = new(1, Guid.NewGuid(), "123", new("123", device, "AQ", now, new('a', 64)), new(device, "default"),
            [new("123", device, Guid.NewGuid().ToString(), "AAAAAAAAAAAAAAAAAAAAAA", new(42, now))], ["launch", "stop"], scope, new(3, 10, 6), now, 1, Roles: [], StopTargets: []);
        var budget = Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length);
        Assert.False(new GrantStore(Profile, key, Writer(budget), scope, clock).Issue(grant).Usable);
        Assert.True(File.Exists(older));
        Assert.NotEqual(GrantStoreProblem.AuditIncomplete, new GrantStore(Profile, key, Writer(budget), scope, clock).TryGetUsable(grant.Id, 1).Problem);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Reservations_in_the_other_stream_cannot_refuse_an_admitted_terminal_or_ordinary_append(bool terminal)
    {
        var writer = Writer(terminal ? 32000 : 1000);
        var launch = Intent() with { Action = "session.launch" };
        Assert.True(writer.Append(launch));
        if (terminal)
        {
            Assert.True(writer.Append(Intent()));
            var archive = Directory.CreateDirectory(Path.Combine(Audit, "archive")).FullName;
            var used = Directory.GetFiles(Audit, "launches-*.jsonl").Sum(f => new FileInfo(f).Length);
            File.WriteAllBytes(Path.Combine(archive, "launches-fixture.jsonl"), new byte[AgentAuditLog.MaxLaunchBytes - used - 2000]);
        }
        Assert.True(writer.Append(terminal
            ? launch with { Outcome = "started", Gate = launch.Gate! with { Phase = "terminal" } }
            : Lookup));
    }

    [Theory]
    [InlineData(-1, "none"), InlineData(0, "none"), InlineData(1, "none"), InlineData(2, "none"), InlineData(3, "none")]
    [InlineData(-1, "active"), InlineData(-1, "unresolved"), InlineData(-1, "attempted"), InlineData(-1, "reserved"), InlineData(-1, "unknown"), InlineData(-1, "unknown-action")]
    [InlineData(-1, "optional"), InlineData(-1, "adopted-zero"), InlineData(-1, "adopted-positive"), InlineData(-1, "adopted-invalid")]
    public void A_full_anchored_day_retires_before_admission_only_when_settled_even_after_interruption(int step, string hold)
    {
        const long budget = 16000;
        if (hold is "adopted-zero" or "adopted-invalid") { Assert.True(Writer(budget).Append(Optional() with { Chain = [] })); }
        var intent = Intent(); intent = intent with { Gate = intent.Gate! with { Run = hold == "active" ? intent.Gate.Run : Guid.Empty } };
        Assert.True(Writer(budget).Append(intent));
        if (hold != "unresolved") { Assert.True(Writer(budget).Append(Terminal(intent, hold is "attempted" or "reserved" ? hold : "ended"))); }
        if (hold == "adopted-positive") { File.Delete(Path.Combine(Audit, "agents.head")); Assert.True(Writer(budget).Bootstrap()); }
        for (var i = 0; i < (hold is "unresolved" or "attempted" or "reserved" ? 2 : 3); i++)
        {
            var filler = Intent();
            Assert.True(Writer(budget).Append(hold is "optional" or "unknown-action"
                ? Optional() with { Action = hold == "optional" ? "agent.send" : "future.required-evidence" }
                : Terminal(filler, "failed") with { Chain = Optional().Chain[..14], Gate = filler.Gate! with { Run = Guid.Empty, Phase = "terminal" } }));
        }
        if (hold == "unknown") { PublishRow(row => row["futureEvidence"] = true); }
        var headFile = Path.Combine(Audit, "agents.head");
        if (hold == "adopted-invalid")
        { var head = JsonNode.Parse(File.ReadAllText(headFile))!; head["adoptedPrefix"]!["length"] = -1; File.WriteAllText(headFile, head.ToJsonString()); }
        clock.Advance(TimeSpan.FromDays(31));
        var next = Intent();
        if (hold is "active" or "unresolved" or "attempted" or "reserved" or "unknown" or "unknown-action")
        {
            Assert.False(Writer(budget).Append(next));
            Assert.Contains(GateAuditProjection.Load(Profile).Rows, row => row.Gate?.Operation == intent.Gate!.Operation);
            return;
        }
        if (step >= 0)
        {
            var interrupted = new AgentAuditLog(Profile, clock, messages.Add, budget)
            { DeviceKey = key, CompactionStep = at => { if (at == step) { throw new IOException("fixture interrupted retirement"); } } };
            Assert.False(interrupted.Append(next));
        }
        Assert.True(Writer(budget).Append(next), string.Join("\n", messages));
        Assert.True(Writer(budget).Append(Terminal(next)));
        Assert.True(Writer(budget).Verify().Intact);
        Assert.True(GateAuditProjection.Load(Profile).Complete);
        Assert.Equal(hold == "optional" ? 0 : 5, AgentAuditLog.RetainedThrough(Audit));
        if (hold.StartsWith("adopted-", StringComparison.Ordinal))
        {
            var head = JsonNode.Parse(File.ReadAllText(headFile))!;
            Assert.Equal(hold == "adopted-positive" ? 2 : 0, head["adoptedGatedRows"]!.GetValue<int>());
            Assert.Equal(hold == "adopted-zero", head["adoptedPrefix"]!["empty"]!.GetValue<bool>());
        }
        Assert.InRange(Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length), 1, budget);
    }
}
