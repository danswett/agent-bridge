using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class AuditStorageBoundTests : IDisposable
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

    [Fact]
    public void Anchored_fragments_keep_their_incomplete_marker_without_permanently_blocking_appends()
    {
        Assert.True(Writer(32000).Append(Intent()));
        var file = Assert.Single(Directory.GetFiles(Audit, "agents-*.jsonl"));
        File.AppendAllText(file, "{\"torn\":");
        Assert.True(Writer(32000).Append(Optional()));
        Assert.True(Writer(32000).Append(Optional()));
        Assert.Contains("\"previousTailIncomplete\":true", File.ReadAllText(file));
        Assert.False(GateAuditProjection.Load(Profile).Complete);
    }

    [Fact]
    public void Reservations_advance_locally_and_rescan_after_another_writer()
    {
        var writer = Writer(32000); var intent = Intent();
        Assert.True(writer.Append(intent));
        Assert.True(writer.Append(intent with { Outcome = "ended", Gate = intent.Gate! with { Phase = "terminal" } }));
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
        Assert.True(Writer(16000).Append(intent with { Outcome = "ended", Gate = intent.Gate! with { Phase = "terminal" } }));
    }

    static AgentAuditEntry Lookup => new("local", "request", "person:local", [], "lookup", "profile", "found");
    static AgentAuditEntry Terminal(AgentAuditEntry intent, string outcome = "ended") => intent with { Outcome = outcome, Gate = intent.Gate! with { Phase = "terminal" } };
    sealed class FlushFails(string file, FileStreamOptions options) : FileStream(file, options)
    { public override void Flush(bool flushToDisk) { base.Flush(flushToDisk); throw new IOException("fixture flush failed after the bytes landed"); } }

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
        for (var i = 0; i < 50 && !refused; i++) { refused = !Writer(budget).Append(Lookup); }
        Assert.True(refused);
        Assert.Equal(GrantStoreProblem.None, new GrantStore(Profile, key, Writer(budget), scope, clock).TryGetUsable(grant.Id, 1).Problem);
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
            : new("local", "request", "person:local", [], "lookup", "profile", "found")));
    }

    [Theory]
    [InlineData(-1, "none"), InlineData(0, "none"), InlineData(1, "none"), InlineData(2, "none"), InlineData(3, "none")]
    [InlineData(-1, "active"), InlineData(-1, "unresolved"), InlineData(-1, "unknown"), InlineData(-1, "unknown-action")]
    [InlineData(-1, "optional"), InlineData(-1, "adopted-zero"), InlineData(-1, "adopted-positive"), InlineData(-1, "adopted-invalid")]
    public void A_full_anchored_day_retires_before_admission_only_when_settled_even_after_interruption(int step, string hold)
    {
        const long budget = 16000;
        if (hold is "adopted-zero" or "adopted-invalid") { Assert.True(Writer(budget).Append(Optional() with { Chain = [] })); }
        var intent = Intent(); intent = intent with { Gate = intent.Gate! with { Run = hold == "active" ? intent.Gate.Run : Guid.Empty } };
        Assert.True(Writer(budget).Append(intent));
        if (hold != "unresolved") { Assert.True(Writer(budget).Append(intent with { Outcome = "ended", Gate = intent.Gate! with { Phase = "terminal" } })); }
        if (hold == "adopted-positive") { File.Delete(Path.Combine(Audit, "agents.head")); Assert.True(Writer(budget).Bootstrap()); }
        for (var i = 0; i < (hold == "unresolved" ? 2 : 3); i++)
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
        if (hold is "active" or "unresolved" or "unknown" or "unknown-action")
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
        Assert.True(Writer(budget).Append(next with { Outcome = "ended", Gate = next.Gate! with { Phase = "terminal" } }));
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

    [Fact]
    public void Stripped_priority_state_remains_inert_without_refusing_replay()
    {
        var records = new List<DeliveryJournalRecord>();
        using (var journal = new DeliveryJournal(new byte[32],
            bytes => records.Add(JsonSerializer.Deserialize<DeliveryJournalRecord>(bytes, ProtocolJson.Options)!), messages.Add))
        { journal.DecidePriority(Guid.NewGuid(), "target", new("agent"), "body", new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true); }
        var stripped = JsonSerializer.SerializeToNode(records[^1], ProtocolJson.Options)!.AsObject();
        stripped.Remove("state");
        records[^1] = stripped.Deserialize<DeliveryJournalRecord>(ProtocolJson.Options)!;
        using var replayed = new DeliveryJournal(new byte[32], _ => { }, messages.Add, records, time: clock);
        Assert.Equal(DeliveryState.Unconfirmed, replayed.State(records[^1].Session, records[^1].Header.Id));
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
        }
        // Model a compatible writer publishing an additional field and its matching durable head.
        PublishRow(row => (field == "futureCoverage" ? row["coverage"]! : row)[field] = true, checkpoint);
        Assert.True(writer.Verify().Intact);
        Assert.True(writer.Append(Optional()));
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
        for (var day = 0; day < 3; day++)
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
            Assert.True(Writer(budget).Append(intent with { Outcome = "ended", Gate = intent.Gate! with { Phase = "terminal" } }));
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
            Assert.True(Writer(budget).Append(intent with { Outcome = "ended", Gate = intent.Gate! with { Phase = "terminal" } }));
        }
    }

    LaneComposition Lane(string folder) => new(() => new AgentMessagingSettings { LaneDelivery = true },
        () => true, new DeliveryGate(clock), new Replier(),
        new LaneScreens((_, _) => Task.FromResult<(bool?, bool?)>((true, true)), clock), folder, messages.Add, clock);

    sealed class Replier : ISessionReplier
    {
        public bool Available => true;
        public Task<ReplyResult> ReplyAsync(ReplyRequest request, string? peer = null,
            CancellationToken cancellationToken = default, DeliveryWatch? watch = null) =>
            throw new InvalidOperationException("The retention fixture never dispatches.");
    }

    [WindowsFact("priority run keys use DPAPI")]
    public void Three_empty_composition_restarts_do_not_leave_three_priority_roots()
    {
        for (var restart = 0; restart < 3; restart++)
        {
            using var lane = Lane(root);
            Assert.Equal(LaneStatus.Ready, lane.Resolve().Status);
        }
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "priority run keys use DPAPI"; } }
    }

    [WindowsTheory]
    [InlineData("torn"), InlineData("corrupt"), InlineData("marker")]
    public void An_unreadable_predecessor_is_preserved_without_refusing_a_fresh_lane(string damage)
    {
        using (var lane = Lane(root))
        { Assert.Equal(DeliveryOfferState.Pending, lane.Offer(Guid.NewGuid(), "target", new("agent"), "body",
            () => true, priority: new("urgent", "fixture")).State); }
        var old = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        var journal = Path.Combine(old, "delivery.jsonl");
        if (damage == "marker" && OperatingSystem.IsWindows())
        { File.WriteAllBytes(Path.Combine(old, "retiring"), ProtectedData.Protect("another run"u8.ToArray(), null, DataProtectionScope.CurrentUser)); }
        else { File.AppendAllText(journal, damage == "torn" ? "{\"torn\":" : "{}\n"); }
        var before = File.ReadAllBytes(journal);
        using var fresh = Lane(root);
        Assert.Equal(LaneStatus.Ready, fresh.Resolve().Status);
        Assert.Equal(before, File.ReadAllBytes(journal));
        Assert.Contains(messages, m => m.StartsWith("priority run retained:", StringComparison.Ordinal));
    }

    [WindowsTheory]
    [InlineData("match"), InlineData("target"), InlineData("sender"), InlineData("ahead")]
    public void A_demoted_mailbox_request_retires_only_after_its_matching_authenticated_terminal(string mismatch)
    {
        using var delivery = new DeliveryJournal(Path.Combine(root, "diagnostics-journal.jsonl"), messages.Add, clock);
        var item = new DeliveryQueueItem(Guid.NewGuid(), "target", "target", new("agent"), "body", "account",
            new(42, clock.GetUtcNow()), clock.GetUtcNow());
        using (var run = new PriorityRun(root, delivery, messages.Add, clock))
        {
            Assert.Equal("normal", run.Journal.DecidePriority(item.Request, item.Target, item.Sender, item.Body,
                new("urgent", "fixture"), null, clock.GetUtcNow(), _ => true).Priority);
            if (mismatch == "ahead" && OperatingSystem.IsWindows())
            {
                var previous = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
                var first = JsonSerializer.Deserialize<DeliveryJournalRecord>(File.ReadLines(Path.Combine(previous, "delivery.jsonl")).First(), ProtocolJson.Options)!;
                new DpapiPriorityAnchor(Path.Combine(previous, "delivery.head")).Store(JsonSerializer.SerializeToUtf8Bytes(new { n = 1, tail = first.Hmac }));
            }
            item = item with { Target = mismatch == "target" ? "other" : item.Target,
                Sender = mismatch == "sender" ? new("other") : item.Sender };
            delivery.Mailboxed(item, "agent", "normal", 100);
        }
        var retained = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        var head = File.ReadAllBytes(Path.Combine(retained, "delivery.head"));
        using (var pending = new PriorityRun(root, delivery, messages.Add, clock)) { Assert.True(Directory.Exists(retained)); }
        Assert.Equal(head, File.ReadAllBytes(Path.Combine(retained, "delivery.head")));
        delivery.CommitMailbox(item.Target, [new(item.Request, "read")]);
        using var settled = new PriorityRun(root, delivery, messages.Add, clock);
        Assert.Equal(mismatch is "target" or "sender", Directory.Exists(retained));
    }

    [WindowsFact("priority run keys use DPAPI")]
    public void Priority_evidence_survives_restart_until_its_delivery_is_authentically_settled()
    {
        var request = Guid.NewGuid();
        using (var lane = Lane(root))
        {
            Assert.Equal(DeliveryOfferState.Pending, lane.Offer(request, "target", new("agent"),
                "fixture body", () => true, priority: new("urgent", "fixture")).State);
        }
        var retained = Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
        var bytes = File.ReadAllBytes(Path.Combine(retained, "delivery.jsonl"));
        using (var restarted = Lane(root))
        {
            Assert.Equal(LaneStatus.Ready, restarted.Resolve().Status);
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(retained, "delivery.jsonl")));
        }
        using (var delivery = new DeliveryJournal(Path.Combine(root, "diagnostics-journal.jsonl"), messages.Add, clock))
        {
            var row = delivery.Find(request)!;
            delivery.Write(row.Session, row.Header, "fixture body", DeliveryState.Dropped);
        }
        using var settled = Lane(root);
        Assert.Equal(LaneStatus.Ready, settled.Resolve().Status);
        Assert.False(Directory.Exists(retained));
        Assert.Single(Directory.GetDirectories(Path.Combine(root, "priority")));
    }
}
