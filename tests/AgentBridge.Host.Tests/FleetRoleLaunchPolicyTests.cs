using System.Net.WebSockets;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;

public sealed class FleetRoleLaunchPolicyTests
{
    const string Session = "11111111-1111-4111-8111-111111111111", Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly DateTimeOffset Now = new(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
    static readonly FleetRoleLaunchPolicy On = new() { Enabled = true, LivePerMachine = 6,
        LaunchesPerCallerPerHour = 3, LeadRoles = ["Chief", "Quality"] };
    static readonly FleetRoleCaller Caller = new(new(RosterFixture.Account, Device, Session, "credential", new(100, Now)),
        ["parent"], "Quality", "quality-2");

    static FleetRoleAccountPolicy Signed(World w, long version, FleetRoleLaunchPolicy policy, string by = "G")
    {
        var record = new FleetRoleAccountPolicy(w.AccountId, version, "Chief", policy, w.Id(by), Now.AddMinutes(-1), []);
        return record with { Sig = World.Keys(by).Sign.Sign(record.Signed()) };
    }

    static FleetRoleDecision Dispatch(Func<FleetRoleAccountRead?> read, RosterVerifier? roster, FleetRoleAccountFence fence,
        FleetRoleLaunchPolicy? local = null, bool hostAllowed = true, List<AgentAuditEntry>? audit = null, bool auditable = true,
        Func<DateTimeOffset>? clock = null, long admitted = 1) =>
        FleetRoleAuthorization.Dispatch(Caller, new(Guid.NewGuid(), LaunchProtocol.Launch, "builder"), admitted,
            local ?? On, hostAllowed, read, roster, fence, clock ?? (() => Now), e => { audit?.Add(e); return auditable; });

    [Fact]
    public void Conflicting_signed_bodies_latch_the_version_refused_until_a_higher_verified_version()
    {
        var w = new World(); w.Genesis(); w.Add("P", "G", "P", "G"); w.Confirm("cP", "G", "P", "P");
        var roster = w.Verifier();
        var fence = new FleetRoleAccountFence();
        var enabled = Signed(w, 1, On);
        var current = enabled;
        var audit = new List<AgentAuditEntry>();
        FleetRoleDecision Queued(long admitted = 1) => Dispatch(() => new(current, Now), roster, fence,
            audit: audit, admitted: admitted);
        Assert.Null(FleetRoleAuthorization.ReadAccount(new(current, Now), roster, fence, Now, out _));
        Assert.Equal(new(true, "none"), Queued());
        current = Signed(w, 1, On);
        Assert.Equal(new(true, "none"), Queued());
        current = Signed(w, 1, On with { Enabled = false }, "P");
        Assert.False(Queued().Allowed);
        current = enabled;
        Assert.Equal(new(false, "policy-version"), Queued());
        current = Signed(w, 2, On) with { Sig = [0x30, 0x00] };
        Assert.Equal(new(false, "person-proof"), Queued());
        current = enabled;
        Assert.Equal(new(false, "policy-version"), Queued());
        current = Signed(w, 2, On);
        Assert.Null(FleetRoleAuthorization.ReadAccount(new(current, Now), roster, fence, Now, out _));
        Assert.Equal(new(false, "policy-version"), Queued());
        Assert.Equal(new(true, "none"), Queued(2));
        current = enabled;
        Assert.Equal(new(false, "policy-version"), Queued());
        Assert.Equal(2, fence.Highest);
        Assert.All(audit.Where(e => e.Outcome == "refused"), e =>
        {
            Assert.Equal("fleet.role.dispatch", e.Action);
            Assert.Contains(e.Reason, new[] { "policy-version", "person-proof" });
        });
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("missing")]
    [InlineData("wrong-policy")]
    [InlineData("wrong-role")]
    [InlineData("malformed")]
    [InlineData("null-field")]
    [InlineData("none")]
    public void Policy_presence_is_bound_to_the_signed_body_and_refusals_are_audited(string proof)
    {
        var w = new World(); w.Genesis();
        w.Add("P", "G", "P", "G", kind: "pwa", presence: proof == "none" ? Presence.None : Presence.WebAuthn);
        w.Confirm("cP", "G", "P", "P");
        var roster = w.Verifier();
        var record = Signed(w, 1, On, "P");
        var body = proof == "wrong-policy" ? (record with { Policy = On with { LivePerMachine = 7 } }).Signed() : record.Signed();
        var uv = RosterFixture.Authenticate(Presence.Challenge(proof == "wrong-role" ? Presence.RoleVeto : Presence.RoleCommand, body));
        record = record with { Uv = proof switch
        {
            "missing" or "none" => null,
            "malformed" => new([], [], []),
            "null-field" => uv with { ClientDataJson = null! },
            _ => uv
        } };
        var fence = new FleetRoleAccountFence();
        var reason = proof == "valid" ? null : "person-proof";
        Assert.Equal(reason, FleetRoleAuthorization.ReadAccount(new(record, Now), roster, fence, Now, out var verified));
        Assert.Equal(proof == "valid" ? record : null, verified);
        Assert.Equal(proof == "valid" ? 1 : 0, fence.Highest);
        var audit = new List<AgentAuditEntry>();
        Assert.Equal(new(proof == "valid", reason ?? "none"), Dispatch(() => new(record, Now), roster, fence, audit: audit));
        var entry = Assert.Single(audit);
        Assert.Equal(("fleet.role.dispatch", proof == "valid" ? "allowed" : "refused", reason ?? "none"),
            (entry.Action, entry.Outcome, entry.Reason));
    }

    [Fact]
    public void A_queued_successor_refuses_when_the_local_policy_removes_its_target_role_but_not_its_caller()
    {
        var w = new World(); w.Genesis();
        var record = Signed(w, 1, On);
        var roster = w.Verifier();
        var fence = new FleetRoleAccountFence();
        var caller = Caller with { RecordedCoordinatorRole = "Chief" };
        var predecessor = "22222222-2222-4222-8222-222222222222";
        var request = new FleetRoleRequest(Guid.NewGuid(), LaunchProtocol.Launch, "Quality",
            Seat: "quality-1", Predecessor: predecessor);
        var state = new FleetRoleSnapshot(w.AccountId, Device, "Chief", new HashSet<string>([Device]), On,
            [new(caller.Seat, "Chief", caller.Subject),
             new("quality-1", "Quality", caller.Subject with { Session = predecessor }, "ended", Fenced: true)], 0, 0);
        Assert.True(FleetRoleAuthorization.Check(caller, request, On, state, true, null, _ => true).Allowed);
        var audit = new List<AgentAuditEntry>();
        FleetRoleDecision Queued(FleetRoleRequest target, FleetRoleLaunchPolicy local) => FleetRoleAuthorization.Dispatch(
            caller, target, 1, local, true, () => new(record, Now), roster, fence, () => Now,
            entry => { audit.Add(entry); return true; });
        Assert.Equal(new(true, "none"), Queued(request, On));
        var narrowed = On with { LeadRoles = ["Chief"] };
        Assert.Equal(new(false, "successor"), Queued(request, narrowed));
        Assert.Equal(new(true, "none"), Queued(new(Guid.NewGuid(), LaunchProtocol.Launch, "builder"), narrowed));
        var refused = Assert.Single(audit, e => e.Outcome == "refused");
        Assert.Equal(("fleet.role.dispatch", "successor", 1L), (refused.Action, refused.Reason,
            refused.RoleAuthorization!.PolicyVersion));
    }

    [Fact]
    public void A_queued_launch_dispatches_only_while_the_person_signed_version_it_was_admitted_under_is_current()
    {
        var w = new World(); w.Genesis();
        var roster = w.Verifier();
        var fence = new FleetRoleAccountFence();
        var current = Signed(w, 1, On);
        // The store confirms each read a moment after dispatch begins.
        var t = Now;
        FleetRoleAccountRead? Read() => new(current, t = t.AddMilliseconds(1));
        var audit = new List<AgentAuditEntry>();
        FleetRoleDecision Queued() => Dispatch(Read, roster, fence, audit: audit, clock: () => t);
        Assert.Equal(new(true, "none"), Queued());
        var entry = Assert.Single(audit);
        Assert.Equal(("fleet.role.dispatch", "allowed", 1L), (entry.Action, entry.Outcome, entry.RoleAuthorization!.PolicyVersion));
        // The person kills launch from the phone while this launch waits behind another start.
        current = Signed(w, 2, On with { Enabled = false });
        Assert.Equal(new(false, "kill-switch"), Queued());
        Assert.Equal(2L, audit[^1].RoleAuthorization!.PolicyVersion);
        // Re-enabling is a new person decision; neither it nor a replay of the admitted record releases the queued launch.
        current = Signed(w, 3, On);
        Assert.Equal(new(false, "policy-version"), Queued());
        current = Signed(w, 1, On);
        Assert.Equal(new(false, "policy-version"), Queued());
        Assert.Equal(3, fence.Highest);
    }

    [Theory]
    [InlineData("local-off", "kill-switch")]
    [InlineData("host-off", "kill-switch")]
    [InlineData("missing", "authority-unavailable")]
    [InlineData("no-record", "authority-unavailable")]
    [InlineData("read-fails", "authority-unavailable")]
    [InlineData("read-json-fails", "authority-unavailable")]
    [InlineData("read-http-fails", "authority-unavailable")]
    [InlineData("read-websocket-fails", "authority-unavailable")]
    [InlineData("stale", "authority-unavailable")]
    [InlineData("clock-rollback", "authority-unavailable")]
    [InlineData("no-roster", "authority-unavailable")]
    [InlineData("other-account", "policy")]
    [InlineData("chief-not-lead", "policy")]
    [InlineData("null-lead-roles", "policy")]
    [InlineData("host-key", "person-proof")]
    [InlineData("probation", "person-proof")]
    [InlineData("unrostered", "person-proof")]
    [InlineData("tampered", "person-proof")]
    [InlineData("bad-signature", "person-proof")]
    [InlineData("local-role-removed", "caller-role")]
    [InlineData("audit-unwritable", "audit-unavailable")]
    public void Unauthenticated_stale_or_unavailable_account_policy_refuses_at_dispatch(string change, string reason)
    {
        var w = new World(); w.Genesis(); w.Add("H", "G", "H", "G", kind: "host"); w.Add("P", "G", "P", "G");
        var record = Signed(w, 1, On, change switch { "host-key" => "H", "probation" => "P", "unrostered" => "X", _ => "G" });
        FleetRoleAccountRead? fresh = new(record, Now);
        Func<FleetRoleAccountRead?> read = () => fresh;
        RosterVerifier? roster = w.Verifier();
        var local = On; var hostAllowed = true; var auditable = true;
        switch (change)
        {
            case "local-off": local = On with { Enabled = false }; break;
            case "host-off": hostAllowed = false; break;
            case "missing": fresh = null; break;
            case "no-record": fresh = new(null, Now); break;
            case "read-fails": read = () => throw new IOException("account store offline"); break;
            case "read-json-fails": read = () => throw new JsonException("malformed account policy"); break;
            case "read-http-fails": read = () => throw new HttpRequestException("account store offline"); break;
            case "read-websocket-fails": read = () => throw new WebSocketException("account store disconnected"); break;
            case "stale": fresh = new(record, Now - FleetRoleAuthorization.MaxAccountReadAge - TimeSpan.FromSeconds(1)); break;
            case "clock-rollback": fresh = new(record, Now.AddSeconds(1)); break;
            case "no-roster": roster = null; break;
            case "other-account": fresh = new(record with { Account = "other@example" }, Now); break;
            case "chief-not-lead": fresh = new(record with { ChiefRole = "SRE" }, Now); break;
            case "null-lead-roles": fresh = new(record with { Policy = On with { LeadRoles = null! } }, Now); break;
            case "tampered": fresh = new(record with { Policy = On with { LivePerMachine = 60 } }, Now); break;
            case "bad-signature": fresh = new(record with { Sig = [0x30, 0x00] }, Now); break;
            case "local-role-removed": local = On with { LeadRoles = ["Chief"] }; break;
            case "audit-unwritable": auditable = false; break;
        }
        var audit = new List<AgentAuditEntry>();
        Assert.Equal(new(false, reason), Dispatch(read, roster, new(), local, hostAllowed, audit, auditable));
        Assert.Equal("fleet.role.dispatch", Assert.Single(audit).Action);
        Assert.Equal(change == "audit-unwritable" ? "allowed" : "refused", audit[0].Outcome);
        Assert.Equal(change == "audit-unwritable" ? "none" : reason, audit[0].Reason);
    }

    static (AgentPolicy Policy, IReadOnlyList<string> Problems) Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return AgentPolicy.Read(doc.RootElement);
    }

    [Fact]
    public void Local_role_policy_is_off_until_explicitly_configured()
    {
        var absent = Read("{}");
        Assert.False(absent.Policy.FleetRoleLaunch.Enabled);
        Assert.Empty(absent.Policy.FleetRoleLaunch.LeadRoles);
        Assert.Empty(absent.Problems);
        var configured = Read("""{"fleetRoleLaunch":{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief","Engineering"]}}""");
        Assert.True(configured.Policy.FleetRoleLaunch.Enabled);
        Assert.Equal(6, configured.Policy.FleetRoleLaunch.LivePerMachine);
        Assert.Equal(3, configured.Policy.FleetRoleLaunch.LaunchesPerCallerPerHour);
        Assert.Equal(["Chief", "Engineering"], configured.Policy.FleetRoleLaunch.LeadRoles);
        Assert.Empty(configured.Problems);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("{}")]
    [InlineData("""{"enabled":true,"livePerMachine":0,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":61,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":0,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":61,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":1.5,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":"3","leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":null,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":[]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief","Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["SG Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":[null]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief"],"grant":"ignored"}""")]
    [InlineData("""{"enabled":true,"enabled":false,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":2147483648,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":true,"leadRoles":["Chief"]}""")]
    public void Invalid_or_incomplete_permission_is_reported_and_never_enabled(string value)
    {
        var result = Read("{\"fleetRoleLaunch\":" + value + "}");
        Assert.Equal(FleetRoleLaunchPolicy.Off, result.Policy.FleetRoleLaunch);
        Assert.Single(result.Problems);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public void Bounds_and_explicit_disable_are_preserved(int cap)
    {
        var result = Read($$$"""{"fleetRoleLaunch":{"enabled":false,"livePerMachine":{{{cap}}},"launchesPerCallerPerHour":{{{cap}}},"leadRoles":["Chief"]}}""");
        Assert.False(result.Policy.FleetRoleLaunch.Enabled);
        Assert.Equal(cap, result.Policy.FleetRoleLaunch.LivePerMachine);
        Assert.Equal(cap, result.Policy.FleetRoleLaunch.LaunchesPerCallerPerHour);
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Role_count_is_bounded_and_invalid_changes_never_replace_the_saved_setting()
    {
        var folder = Directory.CreateTempSubdirectory("ab-role-policy-").FullName;
        try
        {
            string Policy(int roles) => JsonSerializer.Serialize(new { enabled = true, livePerMachine = 6,
                launchesPerCallerPerHour = 3, leadRoles = Enumerable.Range(0, roles).Select(i => $"lead-{i}").ToArray() });
            using var output = new StringWriter();
            using var error = new StringWriter();
            int Set(string key, string value) => ConfigCommands.Run(["config", "set", key, value], folder, output, error);
            Assert.Equal(0, Set("agents.fleetRoleLaunch", Policy(16)));
            var path = Path.Combine(folder, HostSettings.FileName);
            var before = File.ReadAllText(path);
            Assert.Equal(16, HostSettings.Load(folder).Settings.Agents.FleetRoleLaunch.LeadRoles.Count);
            Assert.Equal(1, Set("agents.fleetRoleLaunch", Policy(17)));
            Assert.Contains("Not written", error.ToString());
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(2, Set("agents.fleetRoleLaunch.livePerMachine", "60"));
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.fleetRoleLaunch"], folder, output, error));
            Assert.False(HostSettings.Load(folder).Settings.Agents.FleetRoleLaunch.Enabled);
        }
        finally { Directory.Delete(folder, true); }
    }
}
