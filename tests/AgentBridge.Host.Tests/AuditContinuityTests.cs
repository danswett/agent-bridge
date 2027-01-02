using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// The proven-chain memo is process-wide; other classes' audit folders must not evict it mid-test.
[CollectionDefinition("Audit chain memo", DisableParallelization = true)]
public sealed class AuditChainMemoCollection;

[Collection("Audit chain memo")]
public sealed class AuditContinuityTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "audit-continuity-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero));
    readonly Guid run = Guid.NewGuid();
    string Profile => Path.Combine(root, "default");
    string Audit => Path.Combine(Profile, AgentAuditLog.FolderName);
    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    AgentAuditLog Writer() => new(Profile, clock);
    AgentAuditEntry Entry(bool launch, Guid operation, string phase, string outcome) =>
        new("local", operation.ToString(), "agent:fixture/session", [], launch ? "session.launch" : "session.stop",
            operation.ToString(), outcome, Gate: new GateAuditMetadata(1, operation, run, 0, phase, "local", "agent", operation, "none"));

    void Pair(bool launch)
    {
        var operation = Guid.NewGuid();
        Assert.True(Writer().Append(Entry(launch, operation, "intent", "reserved")));
        Assert.True(Writer().Append(Entry(launch, operation, "terminal", launch ? "started" : "ended")));
    }

    Dictionary<string, byte[]> Snapshot() =>
        Directory.GetFiles(Profile, "*", SearchOption.AllDirectories).ToDictionary(f => f, File.ReadAllBytes);

    void Unchanged(Dictionary<string, byte[]> before)
    {
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(Profile, "*", SearchOption.AllDirectories).Order());
        foreach (var (path, bytes) in before) { Assert.Equal(bytes, File.ReadAllBytes(path)); }
    }

    [Fact]
    public void Complete_replay_after_restart_preserves_both_streams_and_reads_do_not_rewrite_their_anchors()
    {
        Pair(false);
        Pair(true);
        clock.Advance(TimeSpan.FromDays(1));
        Pair(false);
        Pair(true);
        var before = Snapshot();
        for (var restart = 0; restart < 2; restart++)
        {
            Assert.Equal((true, false), Writer().Verify());
            Assert.Equal((true, false), Writer().Verify(launch: true));
            var output = new StringWriter();
            var error = new StringWriter();
            Assert.Equal(0, AuditCommands.Run(["audit"], root, output, error));
            Assert.Empty(error.ToString());
            var report = GateAuditProjection.Read(Profile, run);
            Assert.False(report.Invalidated);
            Assert.Empty(report.IncompleteReasons);
            Assert.Equal(2, report.Totals.Count);
            Assert.All(report.Totals, total => Assert.Equal(2, total.Successes));
        }
        Unchanged(before);
    }

    static AgentAuditEntry Listed() => new("local", Guid.NewGuid().ToString(), "agent:fixture/session", [], "fleet.list", "fleet", "attempted");

    // An append must not re-parse the whole retained history (650-870 ms per call on a fleet host).
    [Fact]
    public void An_append_parses_only_the_rows_written_since_the_last_verified_chain()
    {
        Pair(false);
        Pair(true);
        clock.Advance(TimeSpan.FromDays(1));
        for (var i = 0; i < 40; i++) { Assert.True(Writer().Append(Listed())); }
        AgentAuditLog.ChainRowsRead = 0;
        Assert.True(Writer().Append(Listed()));
        Assert.InRange(AgentAuditLog.ChainRowsRead, 1, 2);
        Assert.Equal((true, false), Writer().Verify());
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
    }

    // #10743: re-hashing ~60 MB up to each memo, 2-3 times per append under the lock, made every other appender fail closed.
    [Fact]
    public void An_append_reads_a_few_lines_however_long_the_history_is()
    {
        Pair(false);
        Pair(true);
        var writer = Writer();
        for (var i = 0; i < 300; i++) { Assert.True(writer.Append(Listed())); }
        clock.Advance(TimeSpan.FromDays(1));
        for (var i = 0; i < 300; i++) { Assert.True(writer.Append(Listed())); }
        var history = Directory.GetFiles(Audit, "*.jsonl").Sum(f => new FileInfo(f).Length);
        AgentAuditLog.ChainBytesRead = 0;
        Assert.True(writer.Append(Listed()));
        Assert.InRange(AgentAuditLog.ChainBytesRead, 1, 8 * 1024);
        Assert.True(history > 100 * 1024, $"history is {history} bytes");
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_closed_day_changed_after_a_verified_read_is_still_found(bool replaced)
    {
        Pair(false);
        Assert.True(Writer().Append(Listed()));
        clock.Advance(TimeSpan.FromDays(1));
        Pair(false);
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
        var file = Path.Combine(Audit, "agents-2026-11-14.jsonl");
        var written = File.GetLastWriteTimeUtc(file);
        // Past the file system's coarse timestamp tick (a few ms on Linux), so the edit's change time differs from the proof's.
        Thread.Sleep(20);
        var changed = File.ReadAllText(file).Replace("\"ended\"", "\"endex\"", StringComparison.Ordinal);
        if (replaced) { File.Delete(file); }
        File.WriteAllText(file, changed);
        File.SetLastWriteTimeUtc(file, written);
        // Linux hands the deleted day's inode to its replacement, and an in-place edit keeps the identity: the change time tells.
        Assert.Equal("coverage-break", AgentAuditLog.Continuity(Profile, false, _ => { }));
        Assert.False(Writer().Verify().Intact);
    }

    // The append's own chain check remembers the day as it was before the append wrote, so the growth that write made must not
    // also excuse a same-size edit made just after it (Copilot review on #10750).
    [Fact]
    public void A_row_changed_right_after_an_append_is_found_without_a_check_in_between()
    {
        Pair(false);
        var writer = Writer();
        for (var i = 0; i < 3; i++) { Assert.True(writer.Append(Listed())); }
        var file = Directory.GetFiles(Audit, "agents-*.jsonl").Single();
        // Past the file system's coarse timestamp tick (a few ms on Linux), so the edit's change time differs from the append's.
        Thread.Sleep(20);
        var text = File.ReadAllText(file);
        Assert.Contains("\"ended\"", text, StringComparison.Ordinal);
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Position = System.Text.Encoding.UTF8.GetByteCount(text[..text.IndexOf("\"ended\"", StringComparison.Ordinal)]);
            stream.Write("\"endex\""u8);
        }
        Assert.Equal("coverage-break", AgentAuditLog.Continuity(Profile, false, _ => { }));
    }

    [Fact]
    public void Opening_a_65th_two_stream_folder_evicts_only_the_oldest_folder()
    {
        var profiles = Enumerable.Range(0, 65).Select(i => Path.Combine(root, $"profile-{i}")).ToArray();
        foreach (var profile in profiles)
        {
            var folder = Directory.CreateDirectory(Path.Combine(profile, AgentAuditLog.FolderName)).FullName;
            foreach (var stream in new[] { "agents", "launches" })
            { File.WriteAllText(Path.Combine(folder, $"{stream}-2026-11-14.jsonl"), "{}\n"); }
        }
        void Check(string profile)
        {
            foreach (var launch in new[] { false, true })
            { Assert.Equal("none", AgentAuditLog.Continuity(profile, launch, _ => { })); }
        }
        foreach (var profile in profiles[..64]) { Check(profile); }
        Check(profiles[64]);
        AgentAuditLog.ChainRowsRead = 0;
        foreach (var profile in profiles[1..]) { Check(profile); }
        Assert.Equal(0, AgentAuditLog.ChainRowsRead);
        Check(profiles[0]);
        Assert.Equal(2, AgentAuditLog.ChainRowsRead);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_warm_BOM_chain_keeps_its_incomplete_tail_until_the_final_LF(bool utf16)
    {
        var folder = Directory.CreateDirectory(Audit).FullName;
        var file = Path.Combine(folder, "agents-2026-11-14.jsonl");
        var encoding = utf16 ? System.Text.Encoding.Unicode : new System.Text.UTF8Encoding(true);
        File.WriteAllText(file, "{}\n{}", encoding);
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
        File.AppendAllText(file, "\n", encoding);
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
        Assert.Equal((true, true), Writer().Verify());
    }

    [Fact]
    public void A_middle_row_changed_in_place_after_a_verified_read_is_still_a_coverage_break()
    {
        Pair(false);
        Assert.True(Writer().Append(Listed()));
        Assert.Equal("none", AgentAuditLog.Continuity(Profile, false, _ => { }));
        var file = Directory.GetFiles(Audit, "agents-*.jsonl").Single();
        var lines = File.ReadAllText(file).Split('\n');
        // Neither the day's root row nor its tail: only the chain itself can show this change.
        var at = Array.FindIndex(lines, l => l.Contains("\"ended\"", StringComparison.Ordinal));
        Assert.InRange(at, 1, lines.Length - 3);
        lines[at] = lines[at].Replace("\"ended\"", "\"endex\"", StringComparison.Ordinal);
        File.WriteAllText(file, string.Join('\n', lines));
        Assert.Equal("coverage-break", AgentAuditLog.Continuity(Profile, false, _ => { }));
    }

    [Theory]
    [InlineData(false, "tail-record"), InlineData(true, "tail-record")]
    [InlineData(false, "tail-day"), InlineData(true, "tail-day")]
    [InlineData(false, "root-day"), InlineData(true, "root-day")]
    [InlineData(false, "missing-lf"), InlineData(true, "missing-lf")]
    public void Restart_retains_coverage_loss_or_framing_uncertainty_without_repairing_evidence(bool launch, string fault)
    {
        Pair(false);
        Pair(true);
        clock.Advance(TimeSpan.FromDays(1));
        Pair(false);
        Pair(true);
        var day = fault == "root-day" ? "2026-11-14" : "2026-11-15";
        var file = Path.Combine(Audit, $"{(launch ? "launches" : "agents")}-{day}.jsonl");
        if (fault == "tail-record") { File.WriteAllText(file, string.Join("\n", File.ReadAllLines(file)[..^1]) + "\n"); }
        else if (fault == "missing-lf") { File.WriteAllText(file, File.ReadAllText(file).TrimEnd('\n')); }
        else { File.Delete(file); }
        var before = Snapshot();
        var framing = fault == "missing-lf";
        for (var restart = 0; restart < 2; restart++)
        {
            var readOnly = Snapshot();
            if (!framing || restart == 0) { Assert.False(Writer().Verify(launch).Intact); }
            var error = new StringWriter();
            var code = AuditCommands.Run(["audit"], root, TextWriter.Null, error);
            Assert.True(code != 0 || error.ToString().Length > 0);
            Assert.Contains(framing ? "incomplete" : "coverage", error.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Profile, error.ToString());
            var report = GateAuditProjection.Read(Profile, run);
            Assert.NotEmpty(report.IncompleteReasons);
            Assert.Contains(framing ? "audit-incomplete" : "coverage-break", report.IncompleteReasons);
            if (!framing)
            {
                Assert.True(report.Invalidated);
            }
            Assert.Equal((framing ? 4 : 3) + restart, report.Totals.Sum(total => total.Successes));
            Unchanged(readOnly);
            if (restart != 0) { continue; }
            if (!framing) { clock.Advance(TimeSpan.FromDays(1)); }
            var operation = Guid.NewGuid();
            Assert.True(Writer().Append(Entry(launch, operation, "intent", "reserved")));
            Assert.True(Writer().Append(Entry(launch, operation, "terminal", launch ? "started" : "ended")));
            Assert.Equal(new long[] { 9, 10 }, GateAuditProjection.Load(Profile).Rows
                .Where(row => row.Gate?.Operation == operation).Select(row => row.Gate!.Sequence));
            foreach (var (path, bytes) in before.Where(pair => pair.Key.EndsWith(".jsonl", StringComparison.Ordinal)))
            {
                var after = File.ReadAllBytes(path);
                Assert.Equal(bytes, framing ? after.Take(bytes.Length).ToArray() : after);
            }
            if (fault is "tail-day" or "root-day") { Assert.False(File.Exists(file)); }
        }
    }
}
