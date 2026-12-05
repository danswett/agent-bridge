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
    FleetRoleAccounting Store(Action<int>? step = null, TimeProvider? time = null) => new(Audit(), time ?? clock) { Step = step };
    sealed class FixedClock(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }
    static string Binding(char c = 'a') => new(c, 64);
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public void Pending_and_confirmed_launches_keep_live_capacity_and_hourly_spend_across_restart()
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.Equal("none", Store().Exited(request.Request, Target).Problem);
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Fact]
    public void Exact_exit_releases_only_live_capacity_and_proven_no_start_refunds_both_budgets()
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        Assert.Equal("binding", Store().Exited(request.Request, Target with { ProcessInstance = new(43, clock.GetUtcNow()) }).Problem);
        Assert.Equal("binding", Store().NoStart(request.Request).Problem);
        Assert.Equal("none", Store().Exited(request.Request, Target).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        clock.Advance(TimeSpan.FromHours(1));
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
        Assert.Equal("pending", Store().Reserve(Caller, request, Binding(), Policy).Reservation!.State);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        var replay = Store().Reserve(Caller, request, Binding(), Policy);
        Assert.Equal("duplicate", replay.Problem);
        Assert.Equal("started", replay.Reservation!.State);
        Assert.Equal(Target, replay.Reservation.Target);
        Assert.Equal("binding", Store().Reserve(Caller, request, Binding('b'), Policy).Problem);
        Assert.Equal("binding", Store().Reserve(Caller with { Subject = Caller.Subject with { Credential = "AQEBAQEBAQEBAQEBAQEBAQ" } },
            request, Binding(), Policy).Problem);
        Assert.Equal("binding", Store().Reserve(Caller, request with { Role = "reviewer" }, Binding(), Policy).Problem);
        Assert.Equal("binding", Store().Confirm(request.Request, Target with { Session = Caller.Subject.Session }).Problem);
    }

    [Fact]
    public void Clock_rollback_refuses_even_replay_and_one_caller_cannot_spend_another_callers_hourly_budget()
    {
        var request = Request();
        var policy = Policy with { LivePerMachine = 2 };
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), policy).Problem);
        var other = Caller with { Subject = Caller.Subject with { Session = Target.Session } };
        Assert.Equal("none", Store().Reserve(other, Request(), Binding(), policy).Problem);
        var backwards = Store(time: new FixedClock(clock.GetUtcNow().AddSeconds(-1)));
        Assert.Equal("clock", backwards.Reserve(Caller, request, Binding(), policy).Problem);
        Assert.Equal("clock", backwards.NoStart(request.Request).Problem);
    }

    [Fact]
    public void Noncanonical_sessions_cannot_create_another_hourly_bucket_or_bind_a_target()
    {
        var request = Request();
        var alias = Caller with { Subject = Caller.Subject with { Session = Guid.Parse(Caller.Subject.Session).ToString("N") } };
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(alias, Request(), Binding(), Policy with { LivePerMachine = 2 }).Problem);
        Assert.Equal("binding", Store().Confirm(request.Request, Target with { Session = Guid.Parse(Target.Session).ToString("N") }).Problem);
    }

    [Fact]
    public void One_registered_session_and_process_can_bind_only_one_request()
    {
        var first = Request();
        var second = Request();
        var policy = Policy with { LivePerMachine = 2, LaunchesPerCallerPerHour = 2 };
        Assert.Equal("none", Store().Reserve(Caller, first, Binding(), policy).Problem);
        Assert.Equal("none", Store().Reserve(Caller, second, Binding(), policy).Problem);
        Assert.Equal("none", Store().Confirm(first.Request, Target).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target with { Session = Caller.Subject.Session }).Problem);
        Assert.Equal("binding", Store().Confirm(second.Request, Target with { ProcessInstance = new(44, DateTimeOffset.UnixEpoch) }).Problem);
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

    [Fact]
    public void A_crash_after_confirmation_audit_keeps_spend_and_the_exact_started_target()
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal("accounting-unavailable", Store(s => { if (s == 2) { throw new IOException("fixture crash"); } })
            .Confirm(request.Request, Target).Problem);
        Assert.Equal(Target, Store().Reserve(Caller, request, Binding(), Policy).Reservation!.Target);
        Assert.Equal("none", Store().Exited(request.Request, Target).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("tamper")]
    [InlineData("rollback")]
    public void Missing_tampered_or_rolled_back_accounting_is_not_reinitialized(string damage)
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        var path = Path.Combine(folder, "fleet-role-accounting.bin");
        var old = File.ReadAllBytes(path);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        if (damage == "delete") { File.Delete(path); }
        else { File.WriteAllBytes(path, damage == "rollback" ? old : [1, 2, 3]); }
        Assert.Equal("accounting-unavailable", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        Assert.NotEmpty(messages);
    }

    [Fact]
    public void Even_an_audit_bound_snapshot_must_have_a_supported_valid_state_shape()
    {
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        var path = Path.Combine(folder, "fleet-role-accounting.bin");
        var state = JsonNode.Parse(File.ReadAllBytes(path))!;
        state["version"] = 0;
        File.WriteAllText(path, state.ToJsonString());
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        Assert.True(Audit().Append(new("local", Guid.NewGuid().ToString("D"),
            AgentProtocol.Principal(Caller.Subject.SourceHost, Caller.Subject.Session), [],
            "fleet.role.accounting", digest, "pending")));
        Assert.Equal("accounting-unavailable", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Theory]
    [InlineData("rows")]
    [InlineData("bytes")]
    [InlineData("write")]
    public void Durable_record_and_byte_limits_fail_closed_without_dropping_replay_bindings(string bound)
    {
        var json = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
        var path = Path.Combine(folder, "fleet-role-accounting.bin");
        var state = JsonNode.Parse(File.ReadAllBytes(path))!;
        var row = state["reservations"]![0]!;
        row["state"] = "no-start";
        var caller = Caller;
        if (bound == "write")
        { caller = Caller with { Chain = Enumerable.Repeat(new string('x', 256), 16).ToArray() };
            row["chain"] = new JsonArray(caller.Chain.Select(c => JsonValue.Create(c[..^1])).ToArray()); }
        state["reservations"] = new JsonArray();
        var count = bound == "write" ? (4 * 1024 * 1024 - state.ToJsonString(json).Length) / (row.ToJsonString(json).Length + 1) : 4096;
        if (bound != "bytes")
        { state["reservations"] = new JsonArray(Enumerable.Range(0, count).Select(_ =>
            { var copy = row.DeepClone(); copy["request"] = Guid.NewGuid().ToString("D"); return copy; }).ToArray()); }
        File.WriteAllText(path, bound == "bytes" ? state.ToJsonString(json).PadRight(4 * 1024 * 1024 + 1) : state.ToJsonString(json));
        var digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
        Assert.True(Audit().Append(new("local", Guid.NewGuid().ToString("D"),
            AgentProtocol.Principal(Caller.Subject.SourceHost, Caller.Subject.Session), [], "fleet.role.accounting", digest, "no-start")));
        Assert.Equal(bound != "bytes" ? "full" : "accounting-unavailable", Store().Reserve(caller, Request(), Binding(), Policy).Problem);
    }

    [Fact]
    public void An_unwritable_audit_or_a_second_receiver_lock_refuses_before_admission()
    {
        Assert.True(Audit().Bootstrap());
        var broken = new AgentAuditLog(folder, clock, messages.Add) { DeviceKey = key,
            OpenAppendStream = (_, _) => throw new UnauthorizedAccessException("fixture audit failure") };
        Assert.Equal("accounting-unavailable", new FleetRoleAccounting(broken, clock)
            .Reserve(Caller, Request(), Binding(), Policy).Problem);
        using (var held = new FileStream(Path.Combine(folder, "fleet-role-accounting.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        { Assert.Equal("accounting-unavailable", Store().Reserve(Caller, Request(), Binding(), Policy).Problem); }
        Assert.Equal("none", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Fact]
    public void The_first_person_grant_rotation_preserves_the_accounting_digest_and_spend()
    {
        var request = Request();
        Assert.Equal("none", Store().Reserve(Caller, request, Binding(), Policy).Problem);
        Assert.Equal("none", Store().Confirm(request.Request, Target).Problem);
        Assert.Null(AuditRotationTests.Rotate(Audit(), key));
        Assert.Equal(Target, Store().Reserve(Caller, request, Binding(), Policy).Reservation!.Target);
        Assert.Equal("none", Store().Exited(request.Request, Target).Problem);
        Assert.Equal("cap", Store().Reserve(Caller, Request(), Binding(), Policy).Problem);
    }

    [Fact]
    public void Disabled_or_invalid_policy_and_non_launch_inputs_never_create_accounting()
    {
        Assert.Equal("policy", Store().Reserve(Caller, Request(), Binding(), Policy with { Enabled = false }).Problem);
        Assert.Equal("policy", Store().Reserve(Caller, Request(), Binding(), Policy with { LivePerMachine = 0 }).Problem);
        Assert.Equal("policy", Store().Reserve(Caller with { RecordedCoordinatorRole = "Quality" }, Request(), Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller with { Subject = Caller.Subject with { SourceHost = "invalid" } }, Request(), Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller with { Chain = new string[AgentAuditLog.MaxChain + 1] }, Request(), Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller, Request() with { Request = Guid.Empty }, Binding(), Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller, Request(), "prompt text", Policy).Problem);
        Assert.Equal("bad-argument", Store().Reserve(Caller, Request() with { Seat = "successor-seat" }, Binding(), Policy).Problem);
        Assert.False(File.Exists(Path.Combine(folder, "fleet-role-accounting.bin")));
    }
}
