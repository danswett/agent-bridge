using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed partial class AuditStorageBoundTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("audit-bound-").FullName;
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    readonly List<string> messages = [];
    readonly P256KeyPair key = P256KeyPair.Generate();
    string Profile => Path.Combine(root, "profile");
    string Audit => Path.Combine(Profile, "audit");
    public void Dispose() { key.Dispose(); Directory.Delete(root, true); }
    AgentAuditLog Writer(long budget) => new(Profile, clock, messages.Add, budget) { DeviceKey = key };
    static AgentAuditEntry Optional() => new("local", "request", "agent:fixture/session",
        Enumerable.Repeat(new string('c', 256), 16).ToArray(), "agent.send", "target", "sent");
    static AgentAuditEntry Intent()
    {
        var id = Guid.NewGuid();
        return new("local", id.ToString(), "person:local", [], "session.stop", id.ToString(), "reserved",
            Gate: new(1, id, Guid.NewGuid(), 0, "intent", "local", "person-client", id, "none"));
    }

    void PublishRow(Action<JsonObject> edit, bool checkpoint = false)
    {
        var file = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        var lines = File.ReadAllLines(file);
        var index = checkpoint ? Array.FindIndex(lines, l => l.Contains("\"audit.checkpoint\"", StringComparison.Ordinal)) : lines.Length - 1;
        var row = JsonNode.Parse(lines[index])!.AsObject(); edit(row); lines[index] = row.ToJsonString();
        for (var i = index + 1; i < lines.Length; i++)
        {
            row = JsonNode.Parse(lines[i])!.AsObject();
            row["previousSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines[i - 1])));
            lines[i] = row.ToJsonString();
        }
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        var headFile = Path.Combine(Audit, "agents.head");
        var head = JsonNode.Parse(File.ReadAllText(headFile))!;
        head["length"] = new FileInfo(file).Length;
        head["tailSha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(lines[^1])));
        File.WriteAllText(headFile, head.ToJsonString());
    }

    static AgentAuditEntry Lookup => new("local", "request", "person:local", [], "lookup", "profile", "found");
    static AgentAuditEntry Terminal(AgentAuditEntry intent, string outcome = "ended") => intent with { Outcome = outcome, Gate = intent.Gate! with { Phase = "terminal" } };
    sealed class FlushFails(string file, FileStreamOptions options) : FileStream(file, options)
    { public override void Flush(bool flushToDisk) { base.Flush(flushToDisk); throw new IOException("fixture flush failed after the bytes landed"); } }

    [Fact]
    public void Anchored_fragments_keep_their_incomplete_marker_without_permanently_blocking_appends()
    {
        Assert.True(Writer(32000).Append(Intent()));
        var file = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        File.AppendAllText(file, "{\"torn\":");
        Assert.True(Writer(32000).Append(Optional()));
        Assert.True(Writer(32000).Append(Optional()));
        clock.Advance(TimeSpan.FromDays(31));
        Assert.True(Writer(32000).Append(Optional()));
        clock.Advance(TimeSpan.FromDays(31));
        Assert.True(Writer(32000).Append(Optional()));
        Assert.Contains("\"previousTailIncomplete\":true", File.ReadAllText(file));
        Assert.False(GateAuditProjection.Load(Profile).Complete);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_keyless_writer_cannot_spend_space_in_days_that_are_still_present(bool flushFails)
    {
        AgentAuditLog Keyless(long budget) => new(Profile, clock, messages.Add, budget);
        var settled = Intent(); settled = settled with { Gate = settled.Gate! with { Run = Guid.Empty } };
        Assert.True(Keyless(64000).Append(settled)); Assert.True(Keyless(64000).Append(Terminal(settled)));
        for (var i = 0; i < 40; i++) { Assert.True(Keyless(64000).Append(Lookup)); }
        clock.Advance(TimeSpan.FromDays(1));
        var before = Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length);
        var budget = before + 1000;
        var writer = new AgentAuditLog(Profile, clock, messages.Add, budget)
        { OpenAppendStream = (f, o) => flushFails ? new FlushFails(f, o) : new FileStream(f, o) };
        Assert.False(writer.Append(Optional()));
        Assert.Equal(before, Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length));
    }

    [Theory]
    [InlineData("fleet.list"), InlineData("agent.renew"), InlineData("lookup")]
    [InlineData("push"), InlineData("audit_write_failed"), InlineData("fleet.resume")]
    [InlineData("fleet.limit.raise"), InlineData("fleet.launch.cap")]
    [InlineData("scripts.admit"), InlineData("scripts.finished"), InlineData("scripts.add")]
    [InlineData("scripts.revoke"), InlineData("scripts.grant-fleet"), InlineData("scripts.revoke-fleet")]
    public void Routine_anchored_days_expire_after_the_retention_window(string action)
    {
        var settled = Intent(); settled = settled with { Gate = settled.Gate! with { Run = Guid.Empty } };
        var writer = Writer(64000);
        Assert.True(writer.Append(settled)); Assert.True(writer.Append(Terminal(settled)));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(writer.Append(Lookup with { Action = action }));
        var old = Directory.GetFiles(Audit, "agents-*.jsonl").Order().Last();
        for (var i = 0; i < 3; i++)
        {
            clock.Advance(TimeSpan.FromDays(31));
            Assert.True(writer.Append(Lookup));
        }
        Assert.False(File.Exists(old), string.Join("\n", messages));
        Assert.True(writer.Verify().Intact);
    }

    [Theory]
    [InlineData("fleet.list"), InlineData("agent.renew"), InlineData("lookup"), InlineData("fleet.find")]
    public void Routine_rows_compact_under_pressure_without_expiring_an_unresolved_run(string action)
    {
        var writer = Writer(16000);
        var intent = Intent();
        Assert.True(writer.Append(intent));
        for (var i = 0; i < 6; i++)
        {
            clock.Advance(TimeSpan.FromDays(1));
            Assert.True(writer.Append(Optional() with { Action = action }), string.Join("\n", messages));
        }
        Assert.True(writer.Verify().Intact);
        Assert.Single(GateAuditProjection.Load(Profile).Rows, row => row.Gate?.Operation == intent.Gate!.Operation);
        Assert.True(Directory.GetFiles(Audit, "agents-*.jsonl").Sum(file => new FileInfo(file).Length) <= 16000);
    }

    [Fact]
    public void A_full_anchored_log_retires_aged_control_days_before_refusing_the_next_append()
    {
        var push = Lookup with { Action = "push" };
        var writer = Writer(64000);
        Assert.True(writer.Append(push));
        var old = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        clock.Advance(TimeSpan.FromDays(1)); Assert.True(writer.Append(push));
        clock.Advance(TimeSpan.FromDays(34)); Assert.True(writer.Append(push));
        var budget = Directory.GetFiles(Audit, "agents-*.jsonl").Sum(file => new FileInfo(file).Length) + 100;
        writer = Writer(budget);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.True(writer.Append(push), string.Join("\n", messages));
        Assert.False(File.Exists(old));
        Assert.True(writer.Verify().Intact);
        Assert.True(Directory.GetFiles(Audit, "agents-*.jsonl").Sum(file => new FileInfo(file).Length) <= budget);
    }

    [Theory]
    [InlineData("[{\"name\":\"notes.txt\"},{\"name\":\"shot.png\",\"size\":34,\"sha256\":\"abc\"}]", true)]
    [InlineData("[{\"name\":\"notes.txt\",\"path\":\"x\"}]", false)]
    [InlineData("[\"notes.txt\"]", false)]
    public void An_aged_day_with_files_rows_retires_and_only_their_known_shape_counts(string files, bool retires)
    {
        var push = Lookup with { Action = "push" };
        var writer = Writer(64000);
        Assert.True(writer.Append(push));
        var old = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        // Model a newer host's agent.send row (#8059) that this host must still read, so a rollback keeps retiring days.
        PublishRow(row => row["files"] = JsonNode.Parse(files));
        clock.Advance(TimeSpan.FromDays(1)); Assert.True(writer.Append(push));
        clock.Advance(TimeSpan.FromDays(34)); Assert.True(writer.Append(push));
        var budget = Directory.GetFiles(Audit, "agents-*.jsonl").Sum(file => new FileInfo(file).Length) + 100;
        writer = Writer(budget);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(retires, writer.Append(push));
        Assert.Equal(!retires, File.Exists(old));
    }

    [Fact]
    public void Unknown_prior_day_actions_are_preserved_under_quota_pressure()
    {
        const long budget = 16000;
        var intent = Intent(); intent = intent with { Gate = intent.Gate! with { Run = Guid.Empty } };
        Assert.True(Writer(budget).Append(intent));
        Assert.True(Writer(budget).Append(Terminal(intent)));
        for (var i = 0; i < 3; i++) { Assert.True(Writer(budget).Append(Optional() with { Action = "future.required-evidence" })); }
        clock.Advance(TimeSpan.FromDays(31));
        Assert.False(Writer(budget).Append(Optional()));
        Assert.Equal(3, GateAuditProjection.Load(Profile).Rows.Count(r => r.Action == "future.required-evidence"));
    }

    // #10743: a compaction that freed nothing re-verified and re-parsed the whole history on every later (refused) append.
    [Fact]
    public void A_compaction_that_frees_nothing_is_not_tried_again_until_something_changes()
    {
        var push = Lookup with { Action = "push" };
        var writer = Writer(8000);
        while (writer.Append(push)) { }
        var rows = File.ReadLines(Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"))).Count();
        AgentAuditLog.ChainRowsRead = 0;
        Assert.False(writer.Append(push));
        Assert.False(writer.Append(Optional()));
        Assert.InRange(AgentAuditLog.ChainRowsRead, 0, 6);
        Assert.True(rows > 20, $"{rows} rows");
        // The next day may retire, so it is tried again.
        clock.Advance(TimeSpan.FromDays(1));
        AgentAuditLog.ChainRowsRead = 0;
        writer.Append(push);
        Assert.True(AgentAuditLog.ChainRowsRead >= rows, $"{AgentAuditLog.ChainRowsRead} of {rows} rows");
    }

    // #10754 review: a valid same-size rewrite (here push rows becoming optional send rows, the chain and head updated) is a
    // change, so a compaction found futile before it is tried again.
    [Fact]
    public void A_same_size_rewrite_makes_a_futile_compaction_worth_trying_again()
    {
        var push = Lookup with { Action = "push" };
        var writer = Writer(8000);
        while (writer.Append(push)) { }
        Assert.False(writer.Append(push));
        var file = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        static string Sha(string line) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(line)));
        var lines = File.ReadAllLines(file);
        var rewritten = lines.ToArray();
        for (var i = 1; i < lines.Length; i++)
        {
            rewritten[i] = lines[i].Replace("\"action\":\"push\"", "\"action\":\"send\"", StringComparison.Ordinal)
                .Replace(Sha(lines[i - 1]), Sha(rewritten[i - 1]), StringComparison.Ordinal);
        }
        var size = new FileInfo(file).Length;
        File.WriteAllText(file, string.Join("\n", rewritten) + "\n");
        Assert.Equal(size, new FileInfo(file).Length);
        var headFile = Path.Combine(Audit, "agents.head");
        var head = JsonNode.Parse(File.ReadAllText(headFile))!;
        head["tailSha256"] = Sha(rewritten[^1]);
        File.WriteAllText(headFile, head.ToJsonString());
        Assert.True(writer.Verify().Intact);
        Assert.True(writer.Append(push), string.Join("\n", messages));
    }

    // #10743: a compaction frees room down to a quarter below the cap, so the next appends do not compact again.
    [Fact]
    public void A_compaction_retires_days_down_to_its_low_water_mark()
    {
        const long budget = 20000;
        var push = Lookup with { Action = "push" };
        var writer = Writer(budget);
        for (var day = 0; day < 6; day++)
        {
            for (var i = 0; i < 8; i++) { Assert.True(writer.Append(push)); }
            clock.Advance(TimeSpan.FromDays(1));
        }
        string Checkpoint() => Directory.GetFiles(Audit, "agents-*.jsonl").SelectMany(File.ReadLines).SingleOrDefault(l => l.Contains("\"audit.checkpoint\"", StringComparison.Ordinal)) ?? "";
        while (Checkpoint().Length == 0) { Assert.True(writer.Append(Optional()), string.Join("\n", messages)); }
        Assert.InRange(Directory.GetFiles(Audit, "agents-*.jsonl").Sum(f => new FileInfo(f).Length), 1, budget * 3 / 4);
        var compacted = Checkpoint();
        Assert.True(writer.Append(Optional()));
        Assert.Equal(compacted, Checkpoint());
        Assert.True(writer.Verify().Intact);
    }

    // A day no one else may read for a while: a sharing violation on Windows, no permission elsewhere.
    static IDisposable Unreadable(string file)
    {
        if (OperatingSystem.IsWindows()) { return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None); }
        var mode = File.GetUnixFileMode(file);
        File.SetUnixFileMode(file, UnixFileMode.None);
        return new Restore(() => { if (!OperatingSystem.IsWindows()) { File.SetUnixFileMode(file, mode); } });
    }
    sealed class Restore(Action undo) : IDisposable { public void Dispose() => undo(); }

    // #10754 review: a compaction that stopped because its verify could not read a day is not "nothing to free".
    [Fact]
    public void A_compaction_stopped_by_a_transient_fault_is_tried_again_by_the_next_append()
    {
        var push = Lookup with { Action = "push" };
        var writer = Writer(64000);
        for (var day = 0; day < 3; day++)
        {
            Assert.True(writer.Append(push));
            for (var i = 0; i < 4; i++) { Assert.True(writer.Append(Optional())); }
            clock.Advance(TimeSpan.FromDays(1));
        }
        var days = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).ToArray();
        // A small row that fits first, so this writer's reservations are read before a day becomes unreadable.
        writer = Writer(days.Sum(f => new FileInfo(f).Length) + 700);
        Assert.True(writer.Append(Lookup), string.Join("\n", messages));
        using (Unreadable(days[1])) { Assert.False(writer.Append(Optional())); }
        Assert.True(writer.Append(Optional()), string.Join("\n", messages));
        Assert.True(writer.Verify().Intact);
    }

    // #10754 review: a head write lost after a gated row, then an ungated append that advances the head's length but not
    // its sequence, must not let the next gated append reuse that row's sequence.
    [Fact]
    public void A_lost_head_write_then_an_ungated_append_never_reuses_a_gate_sequence()
    {
        var writer = Writer(64000);
        Assert.True(writer.Append(Intent()));
        var head = Path.Combine(Audit, "agents.head");
        var before = File.ReadAllBytes(head);
        Assert.True(writer.Append(Intent()));
        File.WriteAllBytes(head, before);
        Assert.True(writer.Append(Lookup), string.Join("\n", messages));
        Assert.True(writer.Append(Intent()), string.Join("\n", messages));
        var sequences = GateAuditProjection.Load(Profile).Rows.Where(r => r.Gate is not null).Select(r => r.Gate!.Sequence).ToArray();
        Assert.Equal(3, sequences.Length);
        Assert.Equal(sequences.Length, sequences.Distinct().Count());
    }

    [Theory]
    [InlineData("previousTailIncomplete", false), InlineData("futureEvidence", false)]
    [InlineData("previousTailIncomplete", true), InlineData("futureEvidence", true)]
    [InlineData("futureCoverage", true)]
    public void Compaction_preserves_recovery_markers_and_unknown_optional_fields(string field, bool checkpoint)
    {
        var writer = Writer(18000);
        Assert.True(writer.Append(Intent()));
        Assert.True(writer.Append(Optional()));
        if (checkpoint)
        {
            Assert.True(writer.Append(Optional()));
            Assert.True(writer.Append(Optional()));
            Assert.True(writer.Append(Optional()));
        }
        // Model a compatible writer publishing an additional field and its matching durable head.
        PublishRow(row => (field == "futureCoverage" ? row["coverage"]! : row)[field] = true, checkpoint);
        Assert.True(writer.Verify().Intact);
        Assert.True(writer.Append(Optional()));
        Assert.True(writer.Append(Optional()), string.Join("\n", messages));
        Assert.True(writer.Append(Optional()), string.Join("\n", messages));
        var evidence = GateAuditProjection.Load(Profile);
        Assert.Contains($"\"{field}\":true", string.Concat(Directory.GetFiles(Audit, "agents-*.jsonl").Select(File.ReadAllText)));
        if (field == "previousTailIncomplete") { Assert.False(evidence.Complete); }
        Assert.Contains(evidence.Rows, r => r.Action == "audit.checkpoint");
    }

    [Fact]
    public async Task A_reader_waiting_on_the_writer_lock_observes_an_interrupted_compaction()
    {
        var writer = Writer(16000); Assert.True(writer.Append(Intent()));
        using var held = new FileStream(Audit + ".lock", FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var started = new ManualResetEventSlim();
        Thread? reader = null;
        var verifying = Task.Run(() => { reader = Thread.CurrentThread; started.Set(); return writer.Verify().Intact; });
        Assert.True(started.Wait(TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => (reader!.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0, TimeSpan.FromSeconds(1)));
        File.WriteAllText(Path.Combine(Audit, "compaction.pending"), "{}");
        held.Dispose();
        Assert.False(await verifying.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Optional_days_compact_around_an_unresolved_run_without_losing_its_evidence()
    {
        const long budget = 16000;
        var intent = Intent(); var operation = intent.Gate!.Operation;
        Assert.True(Writer(budget).Append(intent));
        for (var day = 0; day < 4; day++)
        {
            clock.Advance(TimeSpan.FromDays(31));
            Assert.True(Writer(budget).Append(Optional()));
        }
        Assert.True(Directory.GetFiles(Audit, "agents-*.jsonl", SearchOption.AllDirectories)
            .Sum(f => new FileInfo(f).Length) <= budget);
        var evidence = GateAuditProjection.Load(Profile);
        Assert.True(evidence.Complete);
        Assert.Single(evidence.Rows, r => r.Gate?.Operation == operation);
        Assert.True(Writer(budget).Verify().Intact);
    }

    [Fact]
    public void Retired_evidence_counts_toward_admission_and_is_not_deleted_to_make_room()
    {
        const long budget = 12000;
        Assert.True(Writer(budget).Append(Optional()));
        var retired = Directory.CreateDirectory(Path.Combine(Audit, "retired")).FullName;
        var preserved = Path.Combine(retired, "agents-unresolved.jsonl");
        File.WriteAllBytes(preserved, new byte[budget]);
        var before = File.ReadAllBytes(preserved);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False(Writer(budget).Append(Optional()));
        Assert.Equal(before, File.ReadAllBytes(preserved));
        Assert.Contains(messages, m => m.Contains("quota", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(0, 0), InlineData(1, 0), InlineData(2, 0), InlineData(3, 0), InlineData(1, 1), InlineData(1, 2)]
    public void Compaction_recovers_each_commit_boundary_but_refuses_tampering_or_replay(int step, int damage)
    {
        const long budget = 12000;
        var intent = Intent(); var operation = intent.Gate!.Operation;
        Assert.True(Writer(budget).Append(intent));
        Assert.True(Writer(budget).Append(Optional()));
        Assert.True(Writer(budget).Append(Optional()));
        clock.Advance(TimeSpan.FromDays(31));
        var interrupted = new AgentAuditLog(Profile, clock, messages.Add, budget)
        {
            DeviceKey = key,
            CompactionStep = at => { if (at == step) { throw new IOException("fixture interrupted compaction"); } }
        };
        Assert.False(interrupted.Append(Optional()));
        var image = Path.Combine(Audit, "compaction.image"); var pending = Path.Combine(Audit, "compaction.pending");
        if (step == 0)
        {
            Assert.True(Writer(budget).Append(Terminal(intent)));
            Assert.False(File.Exists(image));
            Assert.True(Writer(budget).Verify().Intact);
            return;
        }
        var savedImage = File.Exists(image) ? File.ReadAllBytes(image) : [];
        var savedPlan = File.ReadAllBytes(pending);
        if (damage == 1) { File.AppendAllText(image, "changed"); }
        Assert.Equal(damage != 1, Writer(budget).Append(Optional()));
        Assert.Equal(damage != 1, Writer(budget).Verify().Intact);
        if (damage == 2)
        {
            var file = Path.Combine(Audit, $"agents-{clock.GetUtcNow():yyyy-MM-dd}.jsonl");
            var before = File.ReadAllBytes(file);
            File.WriteAllBytes(image, savedImage); File.WriteAllBytes(pending, savedPlan);
            Assert.False(Writer(budget).Append(Optional()));
            Assert.Equal(before, File.ReadAllBytes(file));
            return;
        }
        if (damage == 0)
        {
            Assert.Single(GateAuditProjection.Load(Profile).Rows, r => r.Gate?.Operation == operation);
            Assert.True(Writer(budget).Append(Terminal(intent)));
        }
    }
}
