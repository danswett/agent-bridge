using System.Text.Json.Nodes;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #7041 A3 (+#5963): the person acknowledges a proven-lost record once; the audit is whole again from then on.
public sealed class AuditAcknowledgeTests : IDisposable
{
    readonly string profile = Path.Combine(Path.GetTempPath(), "audit-ack-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    readonly P256KeyPair key = P256KeyPair.Generate();
    string Folder => Path.Combine(profile, "audit");
    string Head => Path.Combine(Folder, "agents.head");
    AgentAuditLog Log() => new(profile, clock, _ => { }) { DeviceKey = key };
    public void Dispose() { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }

    bool Append(Guid run)
    {
        var id = Guid.NewGuid();
        clock.Advance(TimeSpan.FromSeconds(1));
        return Log().Append(new AgentAuditEntry("local", id.ToString(), "person:local", [],
            "session.stop", id.ToString(), "reserved", Gate: new GateAuditMetadata(1, id, run, 0, "intent", "local", "person-client", id, "none")));
    }
    string StoredFault() => JsonNode.Parse(File.ReadAllText(Head))!["fault"]!.GetValue<string>();
    string Newest() => Directory.GetFiles(Folder, "agents-*.jsonl").Order().Last();

    [Fact]
    public void An_acknowledged_torn_record_makes_later_runs_whole_and_marks_the_run_that_crossed_it()
    {
        var before = Guid.NewGuid();
        Assert.True(Append(before));
        File.AppendAllText(Newest(), "{\"gate\":");
        Assert.True(Append(before));
        Assert.Equal("audit-incomplete", StoredFault());
        Assert.False(GateAuditProjection.Load(profile).Complete);

        Assert.Equal(["agents"], Log().Acknowledge());
        Assert.Equal("none", StoredFault());
        Assert.Equal("none", AgentAuditLog.Continuity(profile, false, _ => { }));
        Assert.True(GateAuditProjection.Load(profile).Complete);
        Assert.Contains("acknowledged-gap", GateAuditProjection.Read(profile, before).IncompleteReasons);

        // #5963: a stop after the acknowledgement is audited, not refused as unaudited.
        var after = Guid.NewGuid();
        Assert.True(Append(after));
        Assert.Equal("none", StoredFault());
        var reasons = GateAuditProjection.Read(profile, after).IncompleteReasons;
        Assert.DoesNotContain("audit-incomplete", reasons);
        Assert.DoesNotContain("sequence-break", reasons);
        Assert.DoesNotContain("acknowledged-gap", reasons);
        Assert.Equal((true, false), Log().Verify());

        var error = new StringWriter();
        Assert.Equal(0, AuditCommands.Read(["audit", "--profile", Path.GetFileName(profile)], Path.GetDirectoryName(profile)!, TextWriter.Null, error, null));
        Assert.Contains("1 acknowledged gap(s)", error.ToString());
    }

    [Fact]
    public void Nothing_to_acknowledge_or_a_broken_chain_is_refused()
    {
        var run = Guid.NewGuid();
        Assert.True(Append(run));
        Assert.Throws<InvalidOperationException>(() => Log().Acknowledge());
        var lines = File.ReadAllLines(Newest());
        var row = JsonNode.Parse(lines[^1])!;
        row["previousSha256"] = new string('0', 64);
        lines[^1] = row.ToJsonString();
        File.WriteAllText(Newest(), string.Join("\n", lines) + "\n");
        Assert.Throws<InvalidOperationException>(() => Log().Acknowledge());
    }

    [Fact]
    public void A_tampered_acknowledgement_fails_full_verification()
    {
        Assert.True(Append(Guid.NewGuid()));
        File.AppendAllText(Newest(), "{\"gate\":");
        Assert.True(Append(Guid.NewGuid()));
        Log().Acknowledge();
        var lines = File.ReadAllLines(Newest());
        var index = Array.FindLastIndex(lines, l => l.Contains(AgentAuditLog.AcknowledgeAction, StringComparison.Ordinal));
        var row = JsonNode.Parse(lines[index])!;
        row["acknowledgement"]!["through"] = 999;
        lines[index] = row.ToJsonString();
        File.WriteAllText(Newest(), string.Join("\n", lines) + "\n");
        Assert.False(Log().Verify().Intact);
    }
}
