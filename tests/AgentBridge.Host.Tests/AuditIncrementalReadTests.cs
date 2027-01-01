using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Fleet.Grants;
using Xunit;
using Xunit.Abstractions;

namespace AgentBridge.Host.Tests;

// A warm audit read parses only the bytes after each day file's remembered prefix, and its rows, errors and verdict are
// always exactly a cold read's: a changed, shorter, torn or removed file is read again from its first byte.
public sealed class AuditIncrementalReadTests(ITestOutputHelper output) : IDisposable
{
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    const string Principal = "agent:fixture/worker";
    static readonly string Grant = Guid.Parse("99999999-9999-4999-8999-999999999999").ToString("D");
    static readonly string Binding = new('a', 64);
    readonly string root = Path.Combine(Path.GetTempPath(), "audit-incremental-" + Guid.NewGuid().ToString("N"));
    readonly DateTimeOffset today = new(DateTime.UtcNow.Date, TimeSpan.Zero);
    string Profile => Path.Combine(root, "selected");
    string Audit => Path.Combine(Profile, AgentAuditLog.FolderName);
    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    // Valid chained days written directly (an fsync per row would take minutes), each stream with the head an append leaves.
    // Every day has launch intent+terminal pairs in launches-*, and padding plus one gated stop pair in agents-*.
    // The folder is made private as a host's first write would: that narrowing moves every day's change time once, which
    // rightly invalidates what a read remembered, so a fixture starts from the state a running host is in.
    long Seed(int days, int pairsPerDay, int padPerDay, int pad = 600)
    {
        var sequence = Seed(Audit, today, days, pairsPerDay, padPerDay, pad);
        Delivery.Staging.PrivateFolder.Ensure(Audit);
        return sequence;
    }
    internal static long Seed(string Audit, DateTimeOffset today, int days, int pairsPerDay, int padPerDay, int pad = 600)
    {
        Directory.CreateDirectory(Audit);
        File.WriteAllBytes(Audit + ".lock", []);
        long sequence = 0;
        var streams = new[] { false, true }.ToDictionary(l => l, _ => (Previous: new string('0', 64), Files: new List<string>(), Sequence: 0L));
        for (var d = days; d >= 1; d--)
        {
            var at = today.AddDays(-d).AddHours(1);
            foreach (var launch in new[] { true, false })
            {
                var stream = streams[launch];
                var text = new StringBuilder();
                var header = JsonSerializer.Serialize(new { v = 1, previousSha256 = stream.Previous });
                text.Append(header).Append('\n');
                var previous = Hash(header);
                void Add(object row)
                {
                    var line = JsonSerializer.Serialize(row, Web);
                    text.Append(line).Append('\n');
                    previous = Hash(line);
                }
                if (launch)
                {
                    for (var i = 0; i < pairsPerDay; i++)
                    {
                        var id = Guid.NewGuid().ToString("D");
                        var op = Guid.NewGuid();
                        foreach (var terminal in new[] { false, true })
                        {
                            Add(new
                            {
                                at, direction = "local", request = id, principal = Principal, chain = Array.Empty<string>(), action = "session.launch",
                                target = terminal ? Guid.NewGuid().ToString("D") : id, outcome = terminal ? "started" : "reserved", reason = "none",
                                v = 1, previousSha256 = previous, grant = Grant,
                                gate = new GateAuditMetadata(1, op, Guid.Empty, ++sequence, terminal ? "terminal" : "intent", "local", "agent", op, "none",
                                    LaunchBinding: Binding, LaunchProcess: terminal ? new ProcessInstance(700, at) : null),
                            });
                        }
                    }
                }
                else
                {
                    for (var i = 0; i < padPerDay; i++)
                    {
                        Add(new
                        {
                            at, direction = "local", request = Guid.NewGuid().ToString("D"), principal = Principal, chain = Array.Empty<string>(),
                            action = "fleet.list", target = "fleet", outcome = "listed", reason = new string('x', pad), v = 1, previousSha256 = previous,
                        });
                    }
                    var stop = Guid.NewGuid();
                    var session = Guid.NewGuid().ToString("D");
                    foreach (var terminal in new[] { false, true })
                    {
                        Add(new
                        {
                            at, direction = "local", request = stop.ToString("D"), principal = Principal, chain = Array.Empty<string>(), action = "session.stop",
                            target = session, outcome = terminal ? "ended" : "reserved", reason = "none", v = 1, previousSha256 = previous,
                            gate = new GateAuditMetadata(1, stop, Guid.Empty, ++sequence, terminal ? "terminal" : "intent", "local", "agent", stop, "none"),
                        });
                    }
                }
                var file = Path.Combine(Audit, $"{(launch ? "launches" : "agents")}-{at:yyyy-MM-dd}.jsonl");
                File.WriteAllText(file, text.ToString());
                streams[launch] = (previous, [.. stream.Files, file], sequence);
            }
        }
        foreach (var (launch, stream) in streams)
        {
            var last = File.ReadLines(stream.Files[^1]).Last();
            File.WriteAllText(Path.Combine(Audit, launch ? "launches.head" : "agents.head"), JsonSerializer.Serialize(new
            {
                v = 1, root = Path.GetFileName(stream.Files[0]), rootSha256 = Hash(File.ReadLines(stream.Files[0]).First()),
                tail = Path.GetFileName(stream.Files[^1]), tailSha256 = Hash(last), length = new FileInfo(stream.Files[^1]).Length,
                sequence = stream.Sequence, fault = "none",
            }, Web));
        }
        return sequence;
    }

    sealed record Snapshot(int Code, string Error, string Signals, string[] Rows);
    Snapshot Read(params string[] filters)
    {
        var rows = new List<string>();
        var signals = new StringBuilder();
        var error = new StringWriter();
        var printed = new StringWriter();
        var code = AuditCommands.Read(["audit", "--profile", "selected", .. filters], root, printed, error,
            filters.Length == 0 ? row => rows.Add(JsonSerializer.Serialize(row, Web)) : null,
            fault => signals.Append("fault:").Append(fault).Append(';'), boundary: (floor, adopted) => signals.Append($"floor:{floor}/{adopted};"));
        return new(code, error.ToString(), signals.ToString(), filters.Length == 0 ? [.. rows] : printed.ToString().Split('\n'));
    }
    Snapshot Cold(params string[] filters) { AuditCommands.ForgetPrefixes(Audit); return Read(filters); }
    // A warm read, then the same bytes read cold: every field equal.
    Snapshot Equivalent(params string[] filters)
    {
        var warm = Read(filters);
        var cold = Cold(filters);
        Assert.Equal((cold.Code, cold.Error, cold.Signals), (warm.Code, warm.Error, warm.Signals));
        Assert.Equal(cold.Rows, warm.Rows);
        Read(filters);
        return warm;
    }

    AgentAuditEntry Intent(string id, Guid op) => new("local", id, Principal, [], "session.launch", id, "reserved",
        Gate: new GateAuditMetadata(1, op, Guid.Empty, 0, "intent", "local", "agent", op, "none", LaunchBinding: Binding)) { Grant = Grant };
    static AgentAuditEntry Terminal(AgentAuditEntry intent, string session) => intent with { Target = session, Outcome = "started",
        Gate = intent.Gate! with { Phase = "terminal", LaunchProcess = new(700, DateTimeOffset.UtcNow.AddMinutes(-1)) } };

    [Fact]
    public void A_41_MB_history_confirms_a_new_launch_in_under_a_second_once_warm()
    {
        // 27 days of both streams (54 files): 3,051 launch pairs and about 41 MB in all.
        var sequence = Seed(days: 27, pairsPerDay: 113, padPerDay: 1500);
        var bytes = Directory.GetFiles(Audit, "*.jsonl").Sum(f => new FileInfo(f).Length);
        Assert.InRange(bytes, 38_000_000, 46_000_000);
        var clock = Stopwatch.StartNew();
        var cold = GateAuditProjection.Load(Profile);
        var coldMs = clock.ElapsedMilliseconds;
        Assert.True(cold.Complete);
        Assert.Equal(sequence, cold.Rows.Count(r => r.Gate is not null));
        clock.Restart();
        var warm = GateAuditProjection.Load(Profile);
        var warmMs = clock.ElapsedMilliseconds;
        Assert.True(warm.Complete);
        Assert.Equal(cold.Rows.Count, warm.Rows.Count);

        var audit = new AgentAuditLog(Profile);
        var id = Guid.NewGuid().ToString("D");
        var session = Guid.NewGuid().ToString("D");
        var intent = Intent(id, Guid.NewGuid());
        clock.Restart();
        Assert.True(audit.Append(intent));
        var intentMs = clock.ElapsedMilliseconds;
        Assert.True(audit.Append(Terminal(intent, session)));
        AuditCommands.LinesParsed = 0;
        clock.Restart();
        var started = GateLaunchAudit.Started(Profile, id, Principal, Grant, session);
        var startedMs = clock.ElapsedMilliseconds;
        // Only the new day's header and two rows were parsed, not the history.
        Assert.Equal(3, AuditCommands.LinesParsed);
        clock.Restart();
        var (rows, complete) = GateAuditProjection.Load(Profile);
        var loadMs = clock.ElapsedMilliseconds;
        clock.Restart();
        var report = GateAuditProjection.Project(rows, complete, Guid.Empty, rows[^1].Gate!.Operation);
        var projectMs = clock.ElapsedMilliseconds;
        output.WriteLine($"{bytes:N0} bytes, {rows.Count:N0} rows: cold Load {coldMs} ms, warm Load {warmMs} ms, launch intent append {intentMs} ms, "
            + $"Started {startedMs} ms, Load {loadMs} ms, Project {projectMs} ms");

        Assert.Equal((session, 700), (started?.Session, started?.ProcessInstance.Pid));
        Assert.False(report.Invalidated);
        Assert.InRange(startedMs, 0, 999);
        // A cold read of the same bytes gives the same answer.
        AuditCommands.ForgetPrefixes(Audit);
        Assert.Equal(started, GateLaunchAudit.Started(Profile, id, Principal, Grant, session));
    }

    [Fact]
    public void Appends_between_reads_give_exactly_a_cold_reads_rows_errors_and_verdict()
    {
        Seed(days: 3, pairsPerDay: 4, padPerDay: 20, pad: 40);
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        Assert.Equal(0, Equivalent().Code);
        Equivalent("--action", "session.launch");
        Assert.True(audit.Append(new AgentAuditEntry("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered")));
        AuditCommands.LinesParsed = 0;
        Read();
        Assert.Equal(2, AuditCommands.LinesParsed);
        Equivalent();
        var intent = Intent(Guid.NewGuid().ToString("D"), Guid.NewGuid());
        Assert.True(audit.Append(intent));
        Equivalent();
        Assert.True(audit.Append(Terminal(intent, Guid.NewGuid().ToString("D"))));
        Equivalent("--outcome", "started");
        var snapshot = Equivalent();
        Assert.Equal(("", 0), (snapshot.Error, snapshot.Code));

        // A torn final record is never remembered; once the next append terminates it, it reads as malformed, as a cold read does.
        var newest = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).Last();
        File.AppendAllText(newest, "{\"v\":1,\"at\":");
        Assert.Contains("unterminated final record", Equivalent().Error);
        Assert.True(audit.Append(new AgentAuditEntry("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered")));
        Assert.Contains("line 3: malformed record", Equivalent().Error);
    }

    [Theory]
    [InlineData("old", "reason")]
    [InlineData("old", "malformed")]
    [InlineData("newest", "reason")]
    [InlineData("newest", "malformed")]
    public void A_byte_changed_after_a_warm_read_reads_as_cold_never_as_the_remembered_rows(string which, string how)
    {
        Seed(days: 3, pairsPerDay: 4, padPerDay: 20, pad: 40);
        var before = Equivalent();
        Assert.Equal((0, ""), (before.Code, before.Error));
        var files = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).ToArray();
        var file = which == "old" ? files[0] : files[^1];
        var text = File.ReadAllText(file);
        // Same length: an x in a padding reason becomes y, or a row's closing brace becomes a space.
        var at = text.IndexOf("xxxx", StringComparison.Ordinal);
        text = how == "reason" ? text[..at] + "y" + text[(at + 1)..] : text[..(text.IndexOf("}\n", at, StringComparison.Ordinal))] + " " + text[(text.IndexOf("}\n", at, StringComparison.Ordinal) + 1)..];
        File.WriteAllText(file, text);
        var after = Equivalent();
        Assert.NotEqual(before.Rows, after.Rows);
        Assert.False(GateAuditProjection.Load(Profile).Complete);
        if (how == "malformed") { Assert.Equal(1, after.Code); Assert.Contains("malformed record", after.Error); }
        else { Assert.Contains(after.Rows, r => r.Contains("yxxx", StringComparison.Ordinal)); }
    }

    [Theory]
    [InlineData("line")]
    [InlineData("torn")]
    [InlineData("removed")]
    public void A_shortened_or_removed_day_after_a_warm_read_reads_as_cold(string how)
    {
        Seed(days: 3, pairsPerDay: 4, padPerDay: 20, pad: 40);
        var before = Equivalent();
        var files = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).ToArray();
        if (how == "removed") { File.Delete(files[0]); }
        else
        {
            var bytes = File.ReadAllBytes(files[^1]);
            var cut = Array.LastIndexOf(bytes, (byte)'\n', bytes.Length - 2) + 1;
            File.WriteAllBytes(files[^1], bytes[..(how == "line" ? cut : cut + 10)]);
        }
        var after = Equivalent();
        Assert.True(after.Rows.Length < before.Rows.Length);
        Assert.False(GateAuditProjection.Load(Profile).Complete);
    }

    // #10743: every fleet end loads the projection, and every launch intent loads it under the audit lock; re-hashing each
    // remembered prefix made both cost a pass over the whole history.
    [Fact]
    public void An_end_or_a_launch_intent_reads_a_few_lines_however_long_the_history_is()
    {
        Seed(days: 4, pairsPerDay: 20, padPerDay: 400);
        var history = Directory.GetFiles(Audit, "*.jsonl").Sum(f => new FileInfo(f).Length);
        Assert.True(history > 1024 * 1024, $"history is {history} bytes");
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        var warm = Intent(Guid.NewGuid().ToString("D"), Guid.NewGuid());
        Assert.True(audit.Append(warm));
        Assert.True(audit.Append(Terminal(warm, Guid.NewGuid().ToString("D"))));
        Assert.True(GateAuditProjection.Load(Profile).Complete);
        var intent = Intent(Guid.NewGuid().ToString("D"), Guid.NewGuid());
        (AgentAuditLog.ChainBytesRead, AuditCommands.LinesParsed) = (0, 0);
        Assert.True(audit.Append(intent));
        Assert.InRange(AgentAuditLog.ChainBytesRead, 1, 48 * 1024);
        Assert.InRange(AuditCommands.LinesParsed, 0, 3);
        Assert.True(audit.Append(Terminal(intent, Guid.NewGuid().ToString("D"))));
        (AgentAuditLog.ChainBytesRead, AuditCommands.LinesParsed) = (0, 0);
        var (rows, complete) = GateAuditProjection.Load(Profile);
        Assert.InRange(AgentAuditLog.ChainBytesRead, 1, 48 * 1024);
        Assert.InRange(AuditCommands.LinesParsed, 1, 3);
        Assert.True(complete);
        Assert.Contains(rows, r => r.Request == intent.Request && r.Outcome == "started");
        Assert.Equal(Cold().Rows.Length, rows.Count);
    }

    // #10750 review rule, for the projection (mirrors AuditContinuityTests' A_row_changed_right_after_an_append_is_found_without_a_check_in_between):
    // this host's own append carries the remembered prefix forward, but must not excuse a same-size edit made just after it.
    [Fact]
    public void A_row_changed_right_after_an_append_is_not_served_from_the_remembered_prefix()
    {
        Seed(days: 3, pairsPerDay: 4, padPerDay: 20, pad: 40);
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        AgentAuditEntry Reply() => new("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered");
        Assert.True(audit.Append(Reply()));
        Assert.True(audit.Append(Reply()));
        Equivalent();
        Assert.True(audit.Append(Reply()));
        var file = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).Last();
        // Past the file system's coarse timestamp tick (a few ms on Linux), so the edit's change time differs from the append's.
        Thread.Sleep(20);
        var text = File.ReadAllText(file);
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.Position = Encoding.UTF8.GetByteCount(text[..text.IndexOf("\"delivered\"", StringComparison.Ordinal)]);
            stream.Write("\"deliverex\""u8);
        }
        var warm = Read();
        Assert.Contains(warm.Rows, r => r.Contains("deliverex", StringComparison.Ordinal));
        Assert.Equal(Cold().Rows, warm.Rows);
    }

    // Copilot on #10750: a snapshot read finished after an append must not set the shared memos back to the snapshot's
    // length, or the next append parses the whole active day again under the audit lock.
    [Fact]
    public void A_snapshot_read_finished_after_an_append_never_sets_the_memos_back()
    {
        // The last seeded day is today, so it is the day the appends extend.
        Seed(Audit, today.AddDays(1), days: 2, pairsPerDay: 4, padPerDay: 400);
        Delivery.Staging.PrivateFolder.Ensure(Audit);
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        AgentAuditEntry Reply() => new("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered");
        Assert.True(audit.Append(Reply()));
        Assert.True(GateAuditProjection.Load(Profile).Complete);
        Assert.True(audit.Append(Reply()));
        using (var snapshot = AuditSnapshot.Capture(Audit, shared: true))
        {
            Assert.True(audit.Append(Reply()));
            Assert.Equal(0, AuditCommands.Read(["audit", "--profile", "selected"], root, TextWriter.Null, TextWriter.Null, _ => { }, snapshot: snapshot));
        }
        var day = new FileInfo(Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).Last()).Length;
        Assert.True(day > 200 * 1024, $"the active day is {day} bytes");
        AgentAuditLog.ChainBytesRead = 0;
        Assert.True(audit.Append(Reply()));
        Assert.InRange(AgentAuditLog.ChainBytesRead, 1, 48 * 1024);
        AuditCommands.LinesParsed = 0;
        var (rows, complete) = GateAuditProjection.Load(Profile);
        Assert.InRange(AuditCommands.LinesParsed, 1, 4);
        Assert.True(complete);
        Assert.Equal(Cold().Rows.Length, rows.Count);
    }

    // #10754 review: an append between a read's snapshot and its parse must not make the warm read parse the whole day.
    [Fact]
    public void A_read_whose_snapshot_is_behind_an_append_parses_only_the_new_rows()
    {
        Seed(Audit, today.AddDays(1), days: 2, pairsPerDay: 4, padPerDay: 400);
        Delivery.Staging.PrivateFolder.Ensure(Audit);
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        AgentAuditEntry Reply() => new("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered");
        Assert.True(audit.Append(Reply()));
        Assert.True(GateAuditProjection.Load(Profile).Complete);
        Assert.True(audit.Append(Reply()));
        using (var snapshot = AuditSnapshot.Capture(Audit, shared: true))
        {
            Assert.True(audit.Append(Reply()));
            AuditCommands.LinesParsed = 0;
            Assert.Equal(0, AuditCommands.Read(["audit", "--profile", "selected"], root, TextWriter.Null, TextWriter.Null, _ => { }, snapshot: snapshot));
            Assert.InRange(AuditCommands.LinesParsed, 1, 2);
        }
        AuditCommands.LinesParsed = 0;
        var (rows, complete) = GateAuditProjection.Load(Profile);
        Assert.InRange(AuditCommands.LinesParsed, 1, 2);
        Assert.True(complete);
        Assert.Equal(Cold().Rows.Length, rows.Count);
    }

    // #10754 review: an append made while a read is still handing out rows must not be undone by that read's publish.
    [Fact]
    public void An_append_while_a_read_hands_out_rows_is_not_undone_when_it_finishes()
    {
        Seed(Audit, today.AddDays(1), days: 2, pairsPerDay: 4, padPerDay: 400);
        Delivery.Staging.PrivateFolder.Ensure(Audit);
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        AgentAuditEntry Reply() => new("local", Guid.NewGuid().ToString(), Principal, [], "agent.reply", "target", "delivered");
        Assert.True(audit.Append(Reply()));
        Assert.True(GateAuditProjection.Load(Profile).Complete);
        Assert.True(audit.Append(Reply()));
        var appended = false;
        // On a row of the day the appends extend, so that day was already parsed when the append lands.
        Assert.Equal(0, AuditCommands.Read(["audit", "--profile", "selected"], root, TextWriter.Null, TextWriter.Null,
            row => { if (!appended && row.Action == "agent.reply") { appended = true; Assert.True(audit.Append(Reply())); } }));
        Assert.True(appended);
        Assert.True(audit.Append(Reply()));
        AuditCommands.LinesParsed = 0;
        var (rows, complete) = GateAuditProjection.Load(Profile);
        Assert.InRange(AuditCommands.LinesParsed, 1, 3);
        Assert.True(complete);
        Assert.Equal(Cold().Rows.Length, rows.Count);
    }

    // #10750 review rule: growth alone is never trusted. An edit made beside another writer's append reads as cold.
    [Fact]
    public void A_day_edited_and_grown_by_another_writer_reads_as_cold()
    {
        Seed(days: 3, pairsPerDay: 4, padPerDay: 20, pad: 40);
        var before = Equivalent();
        var file = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).Last();
        var text = File.ReadAllText(file);
        var at = text.IndexOf("xxxx", StringComparison.Ordinal);
        File.WriteAllText(file, text[..at] + "y" + text[(at + 1)..] + text[text.LastIndexOf('\n', text.Length - 2)..].TrimStart('\n'));
        var warm = Read();
        Assert.Contains(warm.Rows, r => r.Contains("yxxx", StringComparison.Ordinal));
        Assert.NotEqual(before.Rows, warm.Rows);
    }

    // Another file in a day's place, with its length, last line and last-write time kept, is read from its first byte.
    [Fact]
    public void A_replaced_day_with_its_length_tail_and_time_kept_reads_as_cold()
    {
        Seed(days: 3, pairsPerDay: 4, padPerDay: 20, pad: 40);
        var before = Equivalent();
        var file = Directory.GetFiles(Audit, "agents-*.jsonl").Order(StringComparer.Ordinal).First();
        var written = File.GetLastWriteTimeUtc(file);
        var text = File.ReadAllText(file);
        var at = text.IndexOf("xxxx", StringComparison.Ordinal);
        File.Delete(file);
        File.WriteAllText(file, text[..at] + "y" + text[(at + 1)..]);
        File.SetLastWriteTimeUtc(file, written);
        var after = Equivalent();
        Assert.Contains(after.Rows, r => r.Contains("yxxx", StringComparison.Ordinal));
        Assert.NotEqual(before.Rows, after.Rows);
    }

    // A caller changing a row it was given never changes what a later read of the same bytes gives.
    [Fact]
    public void A_caller_changing_a_rows_chain_never_changes_a_later_read()
    {
        Seed(days: 1, pairsPerDay: 1, padPerDay: 0, pad: 0);
        var audit = new AgentAuditLog(Profile, log: output.WriteLine);
        Assert.True(audit.Append(new AgentAuditEntry("local", Guid.NewGuid().ToString(), Principal, ["parent"], "agent.reply", "target", "delivered")));
        var first = GateAuditProjection.Load(Profile).Rows.Single(r => r.Chain is ["parent"]);
        first.Chain![0] = "changed";
        Assert.Contains(GateAuditProjection.Load(Profile).Rows, r => r.Chain is ["parent"]);
    }
}
