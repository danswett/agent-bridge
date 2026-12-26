using AgentBridge.Host;
using AgentBridge.Host.Reaping;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionReaperStopIntentsTests
{
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-18T05:00:00Z");
    static readonly string Target = SessionReaperPolicyTests.Builder().Id;
    readonly List<string> log = [];

    static AuditCommands.Row Stop(string phase = "intent", string outcome = "attempted") =>
        new(Now.AddMinutes(-1), "person:local", "session.stop", outcome, Request: Guid.NewGuid().ToString(),
            Target: Target, Gate: new(1, Guid.NewGuid(), Guid.NewGuid(), 1, phase, "local", "person-client",
                Guid.NewGuid(), "none"));

    IReadOnlyList<string>? Read(SessionReaperStopHistory history, Func<int>? pending = null) =>
        SessionReaperStopIntents.Read(() => history, pending ?? (() => 0), log.Add, Now);

    static AuditCommands.Row StopOf(Guid operation, long sequence, string phase, string outcome) =>
        new(Now.AddMinutes(-1), "person:local", "session.stop", outcome, Request: Guid.NewGuid().ToString(),
            Target: Target, Gate: new(1, operation, Guid.NewGuid(), sequence, phase, "local", "person-client", Guid.NewGuid(), "none"));

    // Roster cut 16a (#5743): the roster's stop intent is the latest stop row's state, from the same verified journal.
    [Theory]
    [InlineData("intent", "attempted", "attempted")]                                       // pending
    [InlineData("terminal", "ended", "ended")]                                             // applied
    [InlineData("terminal", "refused", "reserved")]                                        // refused: the reservation stands
    [InlineData("terminal", "busy", "reserved")]
    [InlineData("terminal", "unconfirmed", "unconfirmed")]
    [InlineData("terminal", "failed", "unconfirmed")]
    public void The_projection_publishes_the_latest_stop_rows_state_operation_and_sequence(string phase, string outcome, string state)
    {
        var operation = Guid.NewGuid();
        var history = new SessionReaperStopHistory([StopOf(operation, 1, "intent", "attempted"), StopOf(operation, 2, phase, outcome)], true, 0, false);
        var intent = SessionReaperStopIntents.Project(() => history, () => 0, Now)![Target];
        Assert.Equal((state, operation.ToString("D"), 2L), (intent!.State, intent.Id, intent.Revision));
        Assert.True(AgentBridge.Protocol.RosterStopIntent.ValidRow(System.Text.Json.JsonSerializer.SerializeToElement(new { stopIntent = intent },
            AgentBridge.Protocol.ProtocolJson.Options)));
    }

    // A stop refused before its target was bound records the caller's request UUID as the target: a caller that picks another
    // session's id as its request must not publish that session as reserved over its real latest intent; it is unknown, never reserved.
    [Fact]
    public void An_unbound_refusal_naming_another_session_as_its_request_never_publishes_it_as_reserved()
    {
        var operation = Guid.NewGuid();
        var forged = StopOf(Guid.NewGuid(), 3, "terminal", "refused") is var row ? row with { Request = Target, Gate = row.Gate! with { ActorKind = "agent" } } : null!;
        var history = new SessionReaperStopHistory([StopOf(operation, 1, "intent", "attempted"), StopOf(operation, 2, "terminal", "ended"), forged], true, 0, false);
        Assert.Null(SessionReaperStopIntents.Project(() => history, () => 0, Now)![Target]);
        Assert.Null(Assert.Single(SessionReaperStopIntents.Project(() => new([forged], true, 0, false), () => 0, Now)!).Value);
        Assert.Equal([Target], Read(new([forged], true, 0, false)));
    }

    // An older host let a fleet end's request equal its session, so its bound rows look like an unbound refusal: a bound attempt is
    // published as itself, and a refusal that may be bound makes the session unknown, never known none.
    [Fact]
    public void A_historical_fleet_stop_whose_request_equals_its_session_is_never_published_as_none()
    {
        var operation = Guid.NewGuid();
        StopRowOf(1, "intent", "attempted", out var attempted);
        var history = new SessionReaperStopHistory([attempted], true, 0, false);
        Assert.Equal(("attempted", operation.ToString("D")), SessionReaperStopIntents.Project(() => history, () => 0, Now)![Target] is { } i ? (i.State, i.Id) : default);
        StopRowOf(2, "terminal", "refused", out var refused);
        var projected = SessionReaperStopIntents.Project(() => new([attempted, refused], true, 0, false), () => 0, Now)!;
        Assert.True(projected.TryGetValue(Target, out var unknown));
        Assert.Null(unknown);

        void StopRowOf(long sequence, string phase, string outcome, out AuditCommands.Row row) =>
            row = StopOf(operation, sequence, phase, outcome) is var r ? r with { Request = Target, Gate = r.Gate! with { ActorKind = "agent" } } : null!;
    }

    // Only the fleet end writes its request as an unbound target, and it refuses a request equal to its session: a person or Home Assistant
    // stop whose client key happens to equal its session is that session's real stop and is published.
    [Fact]
    public void A_person_stop_whose_request_equals_its_target_is_published()
    {
        var operation = Guid.NewGuid();
        var history = new SessionReaperStopHistory([StopOf(operation, 1, "intent", "attempted") with { Request = Target }], true, 0, false);
        Assert.Equal("attempted", SessionReaperStopIntents.Project(() => history, () => 0, Now)![Target]!.State);
    }

    [Fact]
    public void The_projection_is_unknown_when_the_journal_is_and_empty_when_no_stop_was_recorded()
    {
        Assert.Null(SessionReaperStopIntents.Project(() => new([StopOf(Guid.NewGuid(), 1, "intent", "attempted")], false, 0, false), () => 0, Now));
        Assert.Null(SessionReaperStopIntents.Project(() => new([], true, 0, false), () => 1, Now));
        Assert.Empty(SessionReaperStopIntents.Project(() => new([], true, 0, false), () => 0, Now)!);
    }

    [Fact]
    public void Complete_verified_audit_history_can_report_no_observed_stop_rows()
    {
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<string>>(Read(new([], true, 0, false))));
        Assert.Empty(log);
    }

    [Theory]
    [InlineData("intent", "attempted")]
    [InlineData("terminal", "ended")]
    [InlineData("terminal", "unconfirmed")]
    [InlineData("terminal", "refused")]
    [InlineData("terminal", "busy")]
    public void Every_recorded_stop_remains_reserved_even_after_a_terminal_or_restart(string phase, string outcome)
    {
        var row = Stop(phase, outcome);
        var history = new SessionReaperStopHistory([row, row], true, 0, false);
        Assert.Equal(Target, Assert.Single(Read(history)!));
        Assert.Equal(Target, Assert.Single(Read(history)!));
    }

    [Theory]
    [InlineData("incomplete")]
    [InlineData("missing-head")]
    [InlineData("trimmed")]
    [InlineData("adopted")]
    [InlineData("legacy-stop")]
    [InlineData("invalid-target")]
    [InlineData("invalid-metadata")]
    [InlineData("future-record")]
    [InlineData("non-utc-record")]
    [InlineData("unaudited")]
    public void Unknown_or_partial_history_is_never_an_empty_success(string problem)
    {
        var row = Stop();
        var history = new SessionReaperStopHistory([row], true, 0, false);
        history = problem switch
        {
            "incomplete" => history with { Complete = false },
            "missing-head" => history with { RetainedThrough = null },
            "trimmed" => history with { RetainedThrough = 1 },
            "adopted" => history with { Adopted = true },
            "legacy-stop" => history with { Rows = [row with { Gate = null }] },
            "invalid-target" => history with { Rows = [row with { Target = "SG Builder" }] },
            "invalid-metadata" => history with { Rows = [row with { Gate = row.Gate! with { Incarnation = Guid.Empty } }] },
            "future-record" => history with { Rows = [row with { At = Now.AddSeconds(1) }] },
            "non-utc-record" => history with { Rows = [row with { At = Now.ToOffset(TimeSpan.FromHours(-8)) }] },
            _ => history with { Rows = [row with { Action = "audit_write_failed" }] },
        };
        var intents = Read(history);
        Assert.Null(intents);
        Assert.Single(log);
        var decision = Assert.Single(SessionReaperPolicy.Plan(
            SessionReaperPolicyTests.Snapshot(SessionReaperPolicyTests.Builder()), Now, [], [], intents));
        Assert.False(decision.Eligible);
        Assert.Equal("recorded stop intents unreadable", decision.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_pending_unaudited_stop_before_or_during_the_read_invalidates_history(bool during)
    {
        var pending = during ? 0 : 1;
        var result = SessionReaperStopIntents.Read(() =>
        {
            pending = during ? 1 : 0;
            return new([], true, 0, false);
        }, () => pending, log.Add, Now);
        Assert.Null(result);
        Assert.Single(log);
    }

    [Fact]
    public void An_unaudited_stop_remains_unavailable_while_its_failure_marker_is_being_flushed()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-flush-" + Guid.NewGuid().ToString("N"), "default");
        using var key = P256KeyPair.Generate();
        var clock = new FlushClock();
        var audit = new AgentAuditLog(folder, clock, log.Add) { DeviceKey = key };
        var push = new AgentAuditEntry("local", "fixture", "person:local", [], "push", Target, "sent");
        try
        {
            Assert.True(audit.Append(push));
            audit.RecordUnauditedPerson("stop", Target);
            IReadOnlyList<string>? observed = [];
            var reads = 0;
            clock.BeforeRead = () =>
            {
                if (++reads == 2) { observed = SessionReaperStopIntents.Read(audit, log.Add); }
            };
            Assert.True(audit.Append(push));
            Assert.Equal(2, reads);
            Assert.Equal(0, audit.PendingUnaudited);
            Assert.Contains(GateAuditProjection.Load(folder).Rows, row => row.Action == "audit_write_failed");
            Assert.Null(observed);
        }
        finally { Directory.Delete(Path.GetDirectoryName(folder)!, true); }
    }

    sealed class FlushClock : TimeProvider
    {
        internal Action? BeforeRead;
        public override DateTimeOffset GetUtcNow() { BeforeRead?.Invoke(); return Now; }
    }

    [Fact]
    public void Rolling_back_one_stream_and_its_head_cannot_hide_a_recorded_stop()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-rollback-" + Guid.NewGuid().ToString("N"), "default");
        using var key = P256KeyPair.Generate();
        var audit = new AgentAuditLog(folder, new FakeTimeProvider(Now), log.Add) { DeviceKey = key };
        var row = Stop();
        try
        {
            Assert.True(audit.Append(new("local", row.Request!, row.Principal, [], "session.answer",
                Target, "attempted", Gate: row.Gate! with { Question = Guid.NewGuid() })));
            var directory = Path.Combine(folder, AgentAuditLog.FolderName);
            var file = Assert.Single(Directory.GetFiles(directory, "agents-*.jsonl"));
            var head = Path.Combine(directory, "agents.head");
            var earlierFile = File.ReadAllBytes(file);
            var earlierHead = File.ReadAllBytes(head);
            Assert.True(audit.Append(new("local", row.Request!, row.Principal, [], row.Action,
                Target, row.Outcome, Gate: row.Gate)));
            Assert.True(audit.Append(new("local", Guid.NewGuid().ToString(), row.Principal, [], "session.launch",
                Target, "attempted", Gate: row.Gate)));
            Assert.Equal(Target, Assert.Single(SessionReaperStopIntents.Read(audit, log.Add)!));
            File.WriteAllBytes(file, earlierFile);
            File.WriteAllBytes(head, earlierHead);
            Assert.True(audit.Verify(readOnly: true).Intact);
            Assert.True(audit.Verify(launch: true, readOnly: true).Intact);
            Assert.Null(SessionReaperStopIntents.Read(audit, log.Add));
        }
        finally { Directory.Delete(Path.GetDirectoryName(folder)!, true); }
    }

    [Theory]
    [InlineData("agents-2026-11-18.jsonl", false)]
    [InlineData("launches-2026-11-18.jsonl", false)]
    [InlineData("agents", true)]
    [InlineData("launches", true)]
    public void Oversize_audit_is_unavailable_without_acquiring_the_writer_lock(string name, bool retired)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-budget-" + Guid.NewGuid().ToString("N"), "default");
        using var key = P256KeyPair.Generate();
        var audit = new AgentAuditLog(folder, new FakeTimeProvider(Now), log.Add) { DeviceKey = key };
        try
        {
            Assert.True(audit.Append(new("local", "fixture", "person:local", [], "push", Target, "sent")));
            var directory = Path.Combine(folder, AgentAuditLog.FolderName);
            var path = Path.Combine(directory, name);
            if (retired)
            {
                Assert.True(audit.Append(new("local", "fixture", "person:local", [], "session.launch", Target, "started")));
                Assert.Null(audit.RotateForFirstGrant(key, Guid.NewGuid()));
                Assert.True(Directory.GetFiles(directory).Sum(file => new FileInfo(file).Length) < 256 * 1024);
                path = Assert.Single(Directory.GetFiles(Path.Combine(directory, "retired"), name + "-*.jsonl"));
            }
            using (var file = File.OpenWrite(path)) { file.SetLength(256 * 1024 + 1); }
            using var writer = AgentAuditLog.Lock(directory);
            Assert.Null(SessionReaperStopIntents.Read(audit, log.Add));
            Assert.Single(log);
        }
        finally { Directory.Delete(Path.GetDirectoryName(folder)!, true); }
    }

    [Theory]
    [InlineData("audit_write_failed")]
    [InlineData("session.stop")]
    public void Retiring_ungated_history_makes_native_observations_unavailable_even_with_a_zero_gate_floor(string action)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-retention-" + Guid.NewGuid().ToString("N"), "default");
        using var key = P256KeyPair.Generate();
        var clock = new FakeTimeProvider(Now);
        var audit = new AgentAuditLog(folder, clock, log.Add) { DeviceKey = key };
        var push = new AgentAuditEntry("local", "fixture", "person:local", [], "push", Target, "sent");
        try
        {
            Assert.True(audit.Append(push));
            Assert.True(audit.Append(push with { Action = action, Outcome = "refused" }));
            Assert.Null(SessionReaperStopIntents.Read(audit, log.Add));
            var directory = Path.Combine(folder, AgentAuditLog.FolderName);
            var retired = Assert.Single(Directory.GetFiles(directory, "agents-*.jsonl"));
            clock.Advance(TimeSpan.FromDays(31));
            Assert.True(audit.Append(push));
            clock.Advance(TimeSpan.FromDays(31));
            Assert.True(audit.Append(push));
            Assert.False(File.Exists(retired));
            Assert.Equal(0, AgentAuditLog.RetainedThrough(directory));
            Assert.False(AgentAuditLog.Adopted(directory));
            Assert.True(audit.Verify(readOnly: true).Intact);
            Assert.Null(SessionReaperStopIntents.Read(audit, log.Add));
        }
        finally { Directory.Delete(Path.GetDirectoryName(folder)!, true); }
    }

    [Fact]
    public void Unrelated_actions_are_not_stop_intents()
    {
        var row = Stop() with { Action = "session.launch" };
        Assert.Empty(Read(new([row], true, 0, false))!);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("missing-head")]
    [InlineData("pending-rotation")]
    [InlineData("rotated")]
    [InlineData("corrupt")]
    public void The_native_reader_never_changes_the_fake_profile_or_repairs_missing_evidence(string state)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-audit-" + Guid.NewGuid().ToString("N"), "default");
        using var key = P256KeyPair.Generate();
        var audit = new AgentAuditLog(folder, new FakeTimeProvider(Now), log.Add) { DeviceKey = key };
        var row = Stop();
        try
        {
            Assert.True(audit.Append(new("local", row.Request!, row.Principal, [], row.Action,
                Target, row.Outcome, Gate: row.Gate)));
            var directory = Path.Combine(folder, AgentAuditLog.FolderName);
            if (state == "missing-head") { File.Delete(Path.Combine(directory, "agents.head")); }
            if (state == "pending-rotation") { File.WriteAllText(Path.Combine(directory, "rotation.pending"), "{}"); }
            if (state == "rotated") { Assert.Null(audit.RotateForFirstGrant(key, Guid.NewGuid())); }
            if (state == "corrupt")
            {
                var file = Assert.Single(Directory.GetFiles(directory, "agents-*.jsonl"));
                File.AppendAllText(file, "{broken");
            }
            string[] Contents() => Directory.GetFiles(Path.GetDirectoryName(folder)!, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(file => file + ":" +
                    Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
            var before = Contents();
            if (state == "missing-head")
                Assert.Throws<FileNotFoundException>(() => SessionReaperStopIntents.Read(audit, log.Add));
            else if (state != "complete") { Assert.Null(SessionReaperStopIntents.Read(audit, log.Add)); }
            else { Assert.Equal(Target, Assert.Single(SessionReaperStopIntents.Read(audit, log.Add)!)); }
            Assert.Equal(before, Contents());
        }
        finally
        {
            var root = Path.GetDirectoryName(folder)!;
            if (Directory.Exists(root)) { Directory.Delete(root, true); }
        }
    }

    [Theory]
    [InlineData("empty", true, "dry-run: eligible")]
    [InlineData("recorded", true, "local stop intent already recorded; never retry")]
    [InlineData("unknown", true, "recorded stop intents unreadable")]
    [InlineData("empty", false, "recorded stop intents unreadable")]
    [InlineData("recorded", false, "recorded stop intents unreadable")]
    public async Task The_dry_run_records_observations_but_never_promotes_unknown_global_coverage(
        string kind, bool coverage, string reason)
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-evidence-" + Guid.NewGuid().ToString("N"));
        var history = new SessionReaperStopHistory(kind == "recorded" ? [Stop()] : [], kind != "unknown", 0, false);
        var calls = 0;
        try
        {
            await using var service = new SessionReaperService(folder, "fixture-vm",
                _ => Task.FromResult(new SessionReaperEvidence(
                    SessionReaperPolicyTests.Snapshot(SessionReaperPolicyTests.Builder()), coverage ? [] : null)),
                () => new() { MachineId = "fixture-vm", IsVm = true, OwnerLaptop = false, Live = true },
                log.Add, new FakeTimeProvider(Now))
            {
                ReadStopIntents = () => { calls++; return Read(history); },
            };
            var receipt = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
            Assert.Equal(1, calls);
            Assert.Null(receipt.Problem);
            Assert.Empty(receipt.Ended);
            string[]? observed = kind == "unknown" ? null : kind == "recorded" ? [Target] : [];
            Assert.Equal(observed, receipt.ObservedStopIntents);
            var decision = Assert.Single(receipt.Kept);
            Assert.False(decision.Eligible);
            Assert.Equal(reason, decision.Reason);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task An_audit_reader_failure_is_receipted_as_unknown_without_private_details()
    {
        var folder = Path.Combine(Path.GetTempPath(), "ab-stop-failure-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using var service = new SessionReaperService(folder, "fixture-vm",
                _ => Task.FromResult(new SessionReaperEvidence(
                    SessionReaperPolicyTests.Snapshot(SessionReaperPolicyTests.Builder()), [])),
                () => new(), log.Add, new FakeTimeProvider(Now))
            {
                ReadStopIntents = () => throw new FileNotFoundException("private fixture detail"),
            };
            var receipt = Assert.IsType<SessionReaperReceipt>(await service.CycleAsync());
            Assert.NotNull(receipt.Problem);
            Assert.DoesNotContain("private fixture detail", receipt.Problem);
            Assert.Empty(receipt.Ended);
            Assert.Null(receipt.ObservedStopIntents);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }
}
