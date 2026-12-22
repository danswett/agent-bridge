using System.Text.Json.Nodes;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #7041 A1: a host stopped between the day-file append and the head write lost nothing; the head heals over a whole, chained suffix.
public sealed class AuditSelfHealTests : IDisposable
{
    readonly string profile = Path.Combine(Path.GetTempPath(), "audit-heal-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 8, 12, 0, 0, TimeSpan.Zero));
    readonly Guid run = Guid.NewGuid();
    string Folder => Path.Combine(profile, "audit");
    string Head => Path.Combine(Folder, "agents.head");
    public void Dispose() { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }

    bool Append()
    {
        var id = Guid.NewGuid();
        return new AgentAuditLog(profile, clock, _ => { }).Append(new AgentAuditEntry("local", id.ToString(), "person:local", [],
            "session.stop", id.ToString(), "reserved", Gate: new GateAuditMetadata(1, id, run, 0, "intent", "local", "person-client", id, "none")));
    }
    string Fault() => AgentAuditLog.Continuity(profile, false, _ => { });
    string StoredFault() => JsonNode.Parse(File.ReadAllText(Head))!["fault"]!.GetValue<string>();
    string Newest() => Directory.GetFiles(Folder, "agents-*.jsonl").Order().Last();

    // The head is put back as it was before the last append(s): exactly a stop before WriteHead.
    void LoseHeadWrites(Action appends)
    {
        var checkpoint = File.ReadAllBytes(Head);
        appends();
        File.WriteAllBytes(Head, checkpoint);
    }

    // #9336 b: a reader's snapshot proves the suffix past a lagging head from the bytes it captured, not from a day a writer
    // rewrote on disk since.
    [Fact]
    public void A_lagging_head_heals_from_the_snapshot_after_its_day_is_rewritten_on_disk()
    {
        Assert.True(Append());
        LoseHeadWrites(() => Assert.True(Append()));
        var day = Newest();
        using var snapshot = AuditSnapshot.Capture(Folder, shared: null);
        var first = File.ReadLines(day).First() + "\n";
        // The snapshot's open handle outlives a rename (Windows refuses to replace it in place).
        File.Move(day, Path.Combine(profile, "retired.jsonl"));
        File.WriteAllText(day, first);
        Assert.Equal("none", AgentAuditLog.Within(snapshot, Fault));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_clean_head_behind_complete_chained_lines_heals_and_the_next_append_stores_none(bool nextDay)
    {
        Assert.True(Append());
        LoseHeadWrites(() =>
        {
            Assert.True(Append());
            if (nextDay) { clock.Advance(TimeSpan.FromDays(1)); }
            Assert.True(Append());
        });
        Assert.Equal("none", Fault());
        var reasons = GateAuditProjection.Read(profile, run).IncompleteReasons;
        Assert.DoesNotContain("audit-incomplete", reasons);
        Assert.DoesNotContain("coverage-break", reasons);
        Assert.True(Append());
        Assert.Equal("none", StoredFault());
        Assert.Equal("none", Fault());
    }

    [Theory]
    [InlineData("torn"), InlineData("fragment"), InlineData("chain"), InlineData("sticky")]
    public void Lost_or_unproven_lines_past_the_head_never_heal(string fault)
    {
        Assert.True(Append());
        if (fault == "sticky")
        {
            // A head that already stores audit-incomplete is A3's to acknowledge, not A1's to heal.
            var head = JsonNode.Parse(File.ReadAllText(Head))!;
            head["fault"] = "audit-incomplete";
            File.WriteAllText(Head, head.ToJsonString());
        }
        LoseHeadWrites(() => Assert.True(Append()));
        if (fault == "torn") { File.AppendAllText(Newest(), "{\"gate\":"); }
        if (fault == "fragment")
        {
            // A torn line followed by a row marked previousTailIncomplete: whole lines, but one record was lost.
            File.AppendAllText(Newest(), "{\"gate\":");
            Assert.True(Append());
            Assert.Equal("audit-incomplete", StoredFault());
        }
        if (fault == "chain")
        {
            var lines = File.ReadAllLines(Newest());
            var row = JsonNode.Parse(lines[^1])!;
            row["previousSha256"] = new string('0', 64);
            lines[^1] = row.ToJsonString();
            File.WriteAllText(Newest(), string.Join("\n", lines) + "\n");
        }
        Assert.NotEqual("none", Fault());
        Assert.Contains(fault == "chain" ? "coverage-break" : "audit-incomplete", GateAuditProjection.Read(profile, run).IncompleteReasons);
        if (fault != "chain")
        {
            Assert.True(Append());
            Assert.Equal("audit-incomplete", StoredFault());
            Assert.Equal("audit-incomplete", Fault());
        }
    }
}
