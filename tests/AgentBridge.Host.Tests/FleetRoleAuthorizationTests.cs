using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetRoleAuthorizationTests
{
    const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Receiver = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Session = "11111111-1111-4111-8111-111111111111", Predecessor = "22222222-2222-4222-8222-222222222222";
    static readonly GrantSubject Subject = new("owner", Device, Session, "credential", new(100, DateTimeOffset.UtcNow));
    static readonly FleetRoleLaunchPolicy Policy = new() { Enabled = true, LivePerMachine = 6,
        LaunchesPerCallerPerHour = 3, LeadRoles = ["Chief", "Engineering", "Quality", "SRE"] };
    static FleetRoleCaller Caller(string role = "Chief") => new(Subject, ["parent"], role, "caller-seat");
    static FleetRoleSnapshot Snapshot(string callerRole = "Chief", string targetRole = "Quality") =>
        new("owner", Receiver, "Chief", new HashSet<string>([Device, Receiver], StringComparer.Ordinal), Policy,
            [new("caller-seat", callerRole, Subject),
             new("quality-2", targetRole, Subject with { Session = Predecessor }, "ended", Fenced: true)], 0, 0);
    static FleetRoleRequest Launch(string role = "builder") => new(Guid.NewGuid(), LaunchProtocol.Launch, role);
    static FleetRoleRequest Successor(string role = "Quality") => Launch(role) with { Seat = "quality-2", Predecessor = Predecessor };
    static FleetRoleDecision Check(FleetRoleRequest request, FleetRoleSnapshot? state, FleetRoleCaller? caller = null,
        FleetRoleLaunchPolicy? local = null, bool hostAllowed = true, FleetRoleTarget? target = null) =>
        FleetRoleAuthorization.Check(caller ?? Caller(), request, local ?? Policy, state, hostAllowed, target, _ => true);

    [Theory]
    [InlineData("Chief", "builder")]
    [InlineData("Engineering", "reviewer")]
    [InlineData("Quality", "builder")]
    [InlineData("SRE", "reviewer")]
    public void Every_recorded_lead_class_can_authorize_workers_without_a_grant(string caller, string target)
    {
        Assert.True(Check(Launch(target), Snapshot(caller), Caller(caller)).Allowed);
    }

    [Theory]
    [InlineData("local-off", "kill-switch")]
    [InlineData("account-off", "kill-switch")]
    [InlineData("host-off", "kill-switch")]
    [InlineData("missing", "authority-unavailable")]
    [InlineData("foreign-account", "peer-not-trusted")]
    [InlineData("source-not-fleet", "peer-not-trusted")]
    [InlineData("receiver-not-fleet", "peer-not-trusted")]
    [InlineData("worker-caller", "caller-role")]
    [InlineData("forged-role", "caller-seat")]
    [InlineData("new-process", "caller-seat")]
    [InlineData("fenced-caller", "caller-seat")]
    [InlineData("negative-usage", "policy")]
    [InlineData("duplicate-seat", "seat")]
    public void Unknown_or_revoked_authority_fails_closed(string change, string reason)
    {
        FleetRoleSnapshot? state = Snapshot();
        var caller = Caller();
        var local = Policy;
        switch (change)
        {
            case "local-off": local = Policy with { Enabled = false }; break;
            case "account-off": state = state with { Policy = Policy with { Enabled = false } }; break;
            case "missing": state = null; break;
            case "foreign-account": state = state with { Account = "other" }; break;
            case "source-not-fleet": state = state with { Devices = new HashSet<string>([Receiver]) }; break;
            case "receiver-not-fleet": state = state with { Devices = new HashSet<string>([Device]) }; break;
            case "worker-caller": caller = Caller("builder"); break;
            case "forged-role": caller = Caller("Quality"); break;
            case "new-process": caller = caller with { Subject = Subject with { ProcessInstance = new(101, DateTimeOffset.UtcNow) } }; break;
            case "fenced-caller": state = state with { Seats = [state.Seats[0] with { Fenced = true }] }; break;
            case "negative-usage": state = state with { LiveReservations = -1 }; break;
            case "duplicate-seat": state = state with { Seats = [state.Seats[0], state.Seats[0]] }; break;
        }
        Assert.Equal(new(false, reason), Check(Launch(), state, caller, local, change != "host-off"));
    }

    [Theory]
    [InlineData(6, 0)]
    [InlineData(0, 3)]
    public void Pending_live_and_hourly_spend_obey_the_narrower_local_or_account_cap(int live, int hourly)
    {
        var state = Snapshot() with { LiveReservations = live, CallerLaunchesLastHour = hourly };
        Assert.Equal("cap", Check(Launch(), state).Reason);
        Assert.Equal("cap", Check(Launch(), state with { Policy = Policy with { LivePerMachine = 60,
            LaunchesPerCallerPerHour = 60 } }).Reason);
        Assert.Equal("cap", Check(Launch(), state, local: Policy with { LivePerMachine = 60,
            LaunchesPerCallerPerHour = 60 }).Reason);
    }

    [Theory]
    [InlineData("ended")]
    [InlineData("unreachable")]
    public void A_successor_requires_the_exact_fenced_predecessor_and_seat_not_a_class_wide_singleton(string status)
    {
        var state = Snapshot();
        state = state with { Seats = [.. state.Seats, new("quality-1", "Quality", Subject with { Session = Guid.NewGuid().ToString("D") })] };
        state = state with { Seats = [state.Seats[0], state.Seats[1] with { State = status }, state.Seats[2]] };
        Assert.True(Check(Successor(), state).Allowed);
        Assert.Equal("successor-seat", Check(Successor() with { Seat = "quality-1" }, state).Reason);
        Assert.Equal("successor-seat", Check(Successor() with { Predecessor = Session }, state).Reason);
        Assert.Equal("successor-seat", Check(Successor(), state with { Seats = [state.Seats[0],
            state.Seats[1] with { PendingSuccessor = true }] }).Reason);
        Assert.Equal("successor-seat", Check(Successor(), state with { Seats = [state.Seats[0],
            state.Seats[1] with { Fenced = false }] }).Reason);
        Assert.Equal("successor-seat", Check(Successor(), state with { Seats = [state.Seats[0],
            state.Seats[1] with { State = "active" }] }).Reason);
    }

    [Fact]
    public void Any_lead_can_replace_Chief_but_cannot_replace_another_lead_or_create_a_seat()
    {
        Assert.True(Check(Successor("Chief"), Snapshot("SRE", "Chief"), Caller("SRE")).Allowed);
        Assert.Equal("successor-caller", Check(Successor(), Snapshot("SRE"), Caller("SRE")).Reason);
        Assert.Equal("successor-seat", Check(Successor() with { Seat = "new-seat" }, Snapshot()).Reason);
        Assert.Equal("successor", Check(Launch("Quality"), Snapshot()).Reason);
        Assert.Equal("scope", Check(Launch() with { Seat = "caller-seat" }, Snapshot()).Reason);
    }

    [Theory]
    [InlineData("builder")]
    [InlineData("reviewer")]
    public void End_uses_the_recorded_target_role_and_remains_possible_at_launch_caps(string role)
    {
        var request = new FleetRoleRequest(Guid.NewGuid(), FleetStopCommands.Op, role, Predecessor);
        var state = Snapshot() with { LiveReservations = 6, CallerLaunchesLastHour = 3 };
        Assert.True(Check(request, state, target: new(Predecessor, role)).Allowed);
        Assert.Equal("scope", Check(request, state, target: new(Predecessor, "Quality")).Reason);
        Assert.Equal("scope", Check(request, state, target: new(Session, role)).Reason);
        Assert.Equal("scope", Check(request, state).Reason);
        Assert.Equal("kill-switch", Check(request, state, local: Policy with { Enabled = false }, target: new(Predecessor, role)).Reason);
    }

    [Fact]
    public void Both_decisions_are_audited_with_principal_chain_and_successor_lineage_and_audit_failure_never_allows()
    {
        var entries = new List<AgentAuditEntry>();
        FleetRoleDecision Run(bool writable, FleetRoleLaunchPolicy local) => FleetRoleAuthorization.Check(
            Caller(), Successor(), local, Snapshot(), true, null, entry => { entries.Add(entry); return writable; });
        Assert.True(Run(true, Policy).Allowed);
        Assert.False(Run(true, Policy with { Enabled = false }).Allowed);
        Assert.Equal(new(false, "audit-unavailable"), Run(false, Policy));
        Assert.Equal(["allowed", "refused", "allowed"], entries.Select(e => e.Outcome));
        Assert.All(entries, entry =>
        {
            Assert.Equal(AgentProtocol.Principal(Device, Session), entry.Principal);
            Assert.Equal(["parent"], entry.Chain);
            Assert.Null(entry.Grant);
            Assert.Equal(new FleetRoleAuthorizationAudit(LaunchProtocol.Launch, "Chief", "caller-seat",
                "Quality", null, "quality-2", Predecessor), entry.RoleAuthorization);
        });
    }

    [Fact]
    public void Structured_lineage_survives_the_existing_durable_audit_writer_without_prompt_fields()
    {
        var folder = Directory.CreateTempSubdirectory("ab-role-auth-").FullName;
        try
        {
            var log = new AgentAuditLog(folder);
            Assert.True(FleetRoleAuthorization.Check(Caller(), Successor(), Policy, Snapshot(), true, null,
                entry => log.Append(entry)).Allowed);
            var path = Assert.Single(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "agents-*.jsonl"));
            using var row = JsonDocument.Parse(File.ReadAllLines(path).Last());
            var lineage = row.RootElement.GetProperty("roleAuthorization");
            Assert.Equal(Predecessor, lineage.GetProperty("predecessor").GetString());
            Assert.Equal("quality-2", lineage.GetProperty("seat").GetString());
            Assert.Equal(AgentProtocol.Principal(Device, Session), row.RootElement.GetProperty("principal").GetString());
            Assert.True(log.Verify(launch: false).Intact);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void Unsupported_operations_and_invalid_identifiers_cannot_authorize_or_leak_into_lineage()
    {
        var entries = new List<AgentAuditEntry>();
        var decision = FleetRoleAuthorization.Check(Caller(), Launch() with { Action = "question.answer",
            Role = "private prompt", Session = "credential text", Seat = "private prompt", Predecessor = "credential text" },
            Policy, Snapshot(), true, null, entry => { entries.Add(entry); return true; });
        Assert.Equal("bad-argument", decision.Reason);
        Assert.Equal(new FleetRoleAuthorizationAudit("unknown", "Chief", "caller-seat", "unknown", null, "unknown", null),
            Assert.Single(entries).RoleAuthorization);
    }

    static FleetRoleMachine Machine() => new("owner", Receiver, new HashSet<string>([Device, Receiver]), 0, 0);

    [Theory]
    [InlineData("Engineering", "builder")]
    [InlineData("Quality", "reviewer")]
    public void Machine_permission_needs_no_account_policy_or_seat_but_still_requires_recorded_lead_authority(string lead, string role)
    {
        var caller = Caller(lead) with { Seat = "" };
        Assert.True(FleetRoleAuthorization.CheckMachine(caller, Launch(role), Policy, Machine(), true, null, _ => true).Allowed);
        Assert.Equal("caller-role", FleetRoleAuthorization.CheckMachine(caller with { RecordedCoordinatorRole = "builder" },
            Launch(role), Policy, Machine(), true, null, _ => true).Reason);
    }

    [Theory]
    [InlineData("off", "kill-switch")]
    [InlineData("host", "kill-switch")]
    [InlineData("missing", "authority-unavailable")]
    [InlineData("account", "peer-not-trusted")]
    [InlineData("device", "peer-not-trusted")]
    [InlineData("lead-target", "scope")]
    [InlineData("live", "cap")]
    [InlineData("hour", "cap")]
    public void Machine_mode_preserves_default_off_membership_worker_scope_and_caps(string change, string reason)
    {
        FleetRoleMachine? machine = change == "missing" ? null : Machine();
        if (change == "account") { machine = machine! with { Account = "other" }; }
        if (change == "device") { machine = machine! with { Devices = new HashSet<string>([Receiver]) }; }
        if (change == "live") { machine = machine! with { LiveReservations = 6 }; }
        if (change == "hour") { machine = machine! with { CallerLaunchesLastHour = 3 }; }
        Assert.Equal(reason, FleetRoleAuthorization.CheckMachine(Caller(), Launch(change == "lead-target" ? "Quality" : "builder"),
            change == "off" ? FleetRoleLaunchPolicy.Off : Policy, machine, change != "host", null, _ => true).Reason);
    }

    [Fact]
    public void Machine_end_ignores_launch_caps_but_requires_a_recorded_worker_and_a_writable_attributed_audit()
    {
        var entries = new List<AgentAuditEntry>();
        var request = new FleetRoleRequest(Guid.NewGuid(), FleetStopCommands.Op, "reviewer", Predecessor);
        FleetRoleDecision Run(FleetRoleTarget? target, bool writable) => FleetRoleAuthorization.CheckMachine(Caller(), request,
            Policy, Machine() with { LiveReservations = 6, CallerLaunchesLastHour = 3 }, true, target,
            entry => { entries.Add(entry); return writable; });
        Assert.True(Run(new(Predecessor, "reviewer"), true).Allowed);
        Assert.Equal("scope", Run(new(Predecessor, "Quality"), true).Reason);
        Assert.Equal("audit-unavailable", Run(new(Predecessor, "reviewer"), false).Reason);
        Assert.All(entries, entry => { Assert.Equal(AgentProtocol.Principal(Device, Session), entry.Principal); Assert.Equal(["parent"], entry.Chain); });
    }
}
