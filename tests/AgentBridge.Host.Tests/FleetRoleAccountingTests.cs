using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetRoleAccountingTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-role-accounting-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly FakeTimeProvider clock = new(new(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<string> messages = [];
    static readonly FleetRoleLaunchPolicy Policy = new() { Enabled = true, LivePerMachine = 1,
        LaunchesPerCallerPerHour = 1, LeadRoles = ["Engineering"] };
    static readonly FleetRoleCaller Caller = new(new("123", new('a', 32),
        "11111111-1111-4111-8111-111111111111", "AAAAAAAAAAAAAAAAAAAAAA", new(42, DateTimeOffset.UnixEpoch)),
        ["parent"], "Engineering", "");
    static readonly StopTarget Target = new("22222222-2222-4222-8222-222222222222", new(43, DateTimeOffset.UnixEpoch));
    static FleetRoleRequest Request() => new(Guid.NewGuid(), LaunchProtocol.Launch, "builder");
    AgentAuditLog Audit() => new(folder, clock, messages.Add) { DeviceKey = key };
    FleetRoleAccounting Store(Action<int>? step = null, TimeProvider? time = null, int limit = 4 << 20) =>
        new(Audit(), time ?? clock) { Step = step, MaxBytes = limit };
    string Bin => Path.Combine(folder, "fleet-role-accounting.bin");
    void Commit(string outcome) => Assert.True(Audit().Append(new("local", Guid.NewGuid().ToString("D"),
        AgentProtocol.Principal(Caller.Subject.SourceHost, Caller.Subject.Session), [], "fleet.role.accounting",
        Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Bin))).ToLowerInvariant(), outcome)));
    sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    void Gate(string action) { var op = Guid.NewGuid(); Assert.True(Audit().Append(new("local", op.ToString(), "agent:fixture/session", [],
        action, op.ToString(), "reserved", Gate: new GateAuditMetadata(1, op, op, 0, "intent", "local", "agent", op, "none")))); }
    static string Binding(char c = 'a') => new(c, 64);
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public void Pending_and_started_launches_keep_live_capacity_until_exact_exit_and_proven_no_start_refunds_both_budgets()
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.Equal("binding", Store().Exited(request.Request, Target with { ProcessInstance = new(43, clock.GetUtcNow()) }).Problem);
        Assert.Equal("binding", Store().NoStart(request.Request).Problem);
        Assert.Equal("none", Store().Exited(request.Request, Target).Problem);
        var next = Request();
        Assert.Equal("none", Store().Reserve(Caller, next, Binding(), Policy).Problem);
        Assert.Equal("none", Store().NoStart(next.Request).Problem);
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Fact]
    public void Duplicate_returns_the_recorded_outcome_and_changed_payload_or_authenticated_subject_refuses()
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        var replay = Store().Reserve(Caller, request, Binding(), Policy);
        Assert.Equal("duplicate", replay.Problem);
        Assert.Equal(("started", Target), (replay.Reservation!.State, replay.Reservation.Target));
        Assert.Equal("binding", Store().Reserve(Caller, request, Binding('b'), Policy).Problem);
        Assert.Equal("binding", Store().Reserve(Caller with { Subject = Caller.Subject with { Credential = "AQEBAQEBAQEBAQEBAQEBAQ" } },
            request, Binding(), Policy).Problem);
        Assert.Equal("binding", Store().Reserve(Caller, request with { Role = "reviewer" }, Binding(), Policy).Problem);
        Assert.Equal("binding", Store().Confirm(request.Request, Target with { Session = Caller.Subject.Session }).Problem);
    }

    [Fact]
    public void Clock_rollback_refuses_even_replay_and_refusals_but_not_exact_replays_advance_the_high_water_mark()
    {
        var (request, start) = (Request(), clock.GetUtcNow());
        var policy = Policy with { LivePerMachine = 2 };
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), policy).Problem);
        Assert.Equal("none", Store().Reserve(Caller with { Subject = Caller.Subject with { Session = Target.Session } }, Request(), Binding(), policy).Problem);
        var backwards = Store(time: new FixedClock(start.AddSeconds(-1)));
        Assert.Equal("clock", backwards.Reserve(Caller, request, Binding(), policy).Problem);
        Assert.Equal("clock", backwards.NoStart(request.Request).Problem);
        clock.Advance(TimeSpan.FromSeconds(30));
        var saved = File.ReadAllBytes(Bin);
        Assert.Equal("duplicate", Store().Reserve(Caller, request, Binding(), policy).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), policy).Problem);
        Assert.Equal(saved, File.ReadAllBytes(Bin));
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), policy).Problem);
        Assert.Equal("clock", Store(time: new FixedClock(start.AddMinutes(15))).NoStart(request.Request).Problem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Admission_keeps_byte_room_for_every_pending_launch_to_confirm_or_record_no_start(bool confirm)
    {
        var policy = Policy with { LivePerMachine = 60, LaunchesPerCallerPerHour = 60 };
        var admitted = new List<Guid>();
        long Admit(int limit = 4 << 20)
        {
            var request = Request();
            if (Store(limit: limit).Reserve(Caller, request, Binding(), policy).Problem == "none") { admitted.Add(request.Request); }
            return new FileInfo(Bin).Length;
        }
        var one = Admit();
        // Four pending rows would fill this limit exactly, leaving none of them room to change state.
        var limit = (int)(one + 3 * (Admit() - one));
        Admit(limit); Admit(limit);
        Assert.InRange(admitted.Count, 2, 3);
        Assert.All(admitted.Select((id, i) => confirm
            ? Store(limit: limit).Confirm(id, new(Guid.NewGuid().ToString("D"), new(100 + i, DateTimeOffset.UnixEpoch)))
            : Store(limit: limit).NoStart(id)), result => Assert.Equal("none", result.Problem));
    }

    [Fact]
    public void One_registered_session_and_process_can_bind_only_one_request()
    {
        FleetRoleRequest first = Request(), second = Request();
        var policy = Policy with { LivePerMachine = 2, LaunchesPerCallerPerHour = 2 };
        Assert.Equal("none", Store().Reserve(Caller, first, Binding(), policy).Problem);
        Assert.Equal("none", Store().Reserve(Caller, second, Binding(), policy).Problem);
        Assert.Equal("none", Store().Confirm(first.Request, Target).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target with { Session = Caller.Subject.Session }).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target with { ProcessInstance = new(44, DateTimeOffset.UnixEpoch) }).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target with { Session = Guid.Parse(Target.Session).ToString("N") }).Problem);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void A_crash_before_or_after_the_audit_commit_never_loses_an_admitted_reservation(int step, bool committed)
    {
        var request = Request();
        Assert.Equal("accounting-unavailable", Store(s => { if (s == step) { throw new IOException("fixture crash"); } })
            .Reserve(Caller, request, Binding(), Policy).Problem);
        var recovered = Store().Reserve(Caller, request, Binding(), Policy);
        Assert.Equal(committed ? "duplicate" : "none", recovered.Problem);
        Assert.Equal("pending", recovered.Reservation!.State);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.NotEmpty(messages);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_crash_after_confirmation_audit_or_the_first_grant_rotation_keeps_spend_and_the_exact_target(bool rotate)
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal(rotate ? "none" : "accounting-unavailable", Store(s => { if (s == 2 && !rotate) { throw new IOException("fixture crash"); } })
            .Confirm(request.Request, Target).Problem);
        if (rotate) { Assert.Null(AuditRotationTests.Rotate(Audit(), key)); }
        Assert.Equal(Target, Store().Reserve(Caller, request, Binding(), Policy).Reservation!.Target);
        Assert.Equal("none", Store().Exited(request.Request, Target).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("tamper")]
    [InlineData("rollback")]
    [InlineData("history")]
    [InlineData("head")]
    [InlineData("gap")]
    [InlineData("adopted")]
    public void Missing_tampered_rolled_back_or_unanchored_accounting_is_not_reinitialized(string damage)
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        var old = File.ReadAllBytes(Bin);
        var launches = Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches*").ToDictionary(f => f, File.ReadAllBytes);
        // Restoring launch history beside newer agents evidence, or without its head, must not refund the confirmed launch.
        if (damage is "head" or "gap") { if (damage == "gap") { Gate("session.launch"); } Gate("session.stop"); }
        // The first snapshot anchors launch history, so deleting all of it right then cannot reset accounting.
        if (damage == "history") { Array.ForEach(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "launches-*.jsonl"), File.Delete); }
        else { Assert.Equal("none", Store().Confirm(request.Request, Target).Problem); }
        if (damage is "delete" or "history") { File.Delete(Bin); }
        else { File.WriteAllBytes(Bin, damage == "tamper" ? [1, 2, 3] : old); }
        if (damage is "head" or "gap" or "adopted") { foreach (var (file, bytes) in launches) { File.WriteAllBytes(file, bytes); } }
        if (damage is "head" or "adopted") { File.Delete(Path.Combine(folder, AgentAuditLog.FolderName, "launches.head")); }
        Assert.Equal("accounting-unavailable", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.NotEmpty(messages);
    }

    [Fact]
    public void Even_an_audit_bound_snapshot_must_have_a_supported_valid_state_shape()
    {
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        var state = JsonNode.Parse(File.ReadAllBytes(Bin))!;
        state["version"] = 0;
        File.WriteAllText(Bin, state.ToJsonString());
        Commit("pending");
        Assert.Equal("accounting-unavailable", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Durable_record_and_byte_limits_fail_closed_without_dropping_replay_bindings(bool rows)
    {
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        if (rows)
        {
            var state = JsonNode.Parse(File.ReadAllBytes(Bin))!;
            var row = state["reservations"]![0]!;
            row["state"] = "no-start";
            state["reservations"] = new JsonArray(Enumerable.Range(0, 4096).Select(_ =>
                { var copy = row.DeepClone(); copy["request"] = Guid.NewGuid().ToString("D"); return copy; }).ToArray());
            File.WriteAllText(Bin, state.ToJsonString());
            Commit("no-start");
        }
        // Rows refuse admission; an oversized committed snapshot is unreadable rather than truncated.
        Assert.Equal(rows ? "full" : "accounting-unavailable",
            Store(limit: rows ? 4 << 20 : 64).Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Fact]
    public void An_unwritable_or_concurrently_torn_audit_or_a_second_receiver_lock_refuses_admission()
    {
        Assert.True(Audit().Bootstrap());
        var broken = new AgentAuditLog(folder, clock, messages.Add) { DeviceKey = key,
            OpenAppendStream = (_, _) => throw new UnauthorizedAccessException("fixture audit failure") };
        Assert.Equal("accounting-unavailable", new FleetRoleAccounting(broken, clock)
            .Reserve(Caller, Request(), Binding(), Policy).Problem);
        using (var held = new FileStream(Path.Combine(folder, "fleet-role-accounting.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        { Assert.Equal("accounting-unavailable", Store().Reserve(Caller, Request(), Binding(), Policy).Problem); }
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        // Another writer tearing launch history after the commit append must not leave admission reported as success.
        Assert.Equal("accounting-unavailable", Store(s => { if (s == 1) { File.AppendAllText(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName),
            "launches-*.jsonl").Single(), "{"); } }).Reserve(Caller, Request(), Binding(), Policy with { LivePerMachine = 2, LaunchesPerCallerPerHour = 2 }).Problem);
    }

    [Fact]
    public void Disabled_or_invalid_policy_and_non_launch_inputs_never_create_accounting()
    {
        Assert.Equal("policy", Store().Reserve(Caller, Request(), Binding(), Policy with { Enabled = false }).Problem);
        Assert.Equal("policy", Store().Reserve(Caller, Request(), Binding(), Policy with { LivePerMachine = 0 }).Problem);
        Assert.Equal("policy", Store().Reserve(Caller with { RecordedCoordinatorRole = "Quality" }, Request(), Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller with { Subject = Caller.Subject with { SourceHost = "invalid" } }, Request(), Binding(), Policy).Problem);
        // A noncanonical alias of the same session cannot open another hourly bucket.
        Assert.Equal("bad-argument", Store().Reserve(Caller with { Subject = Caller.Subject with { Session = Guid.Parse(Caller.Subject.Session).ToString("N") } }, Request(), Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller with { Chain = new string[AgentAuditLog.MaxChain + 1] }, Request(), Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller, Request() with { Request = Guid.Empty }, Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller, Request(), "prompt text", Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller, Request() with { Seat = "successor-seat" }, Binding(), Policy).Problem);
        Assert.False(File.Exists(Path.Combine(folder, "fleet-role-accounting.bin")));
    }
}
