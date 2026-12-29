using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #10503 (owner P0): the Chief, the session a person's launch recorded in the role agents.chiefRole names, ends any session of this
// account with no owner step, at whatever scope its launch gave it and with restrictions on. Nobody else gains anything: another lead,
// a machine with no Chief role, and a session an agent launched (no role is ever recorded for it) are refused as before.
public sealed partial class FleetStopTests
{
    readonly string chiefSession = Guid.NewGuid().ToString();
    string ChiefProvenance => Path.Combine(f.Root, "chief-provenance.json");

    // The Chief's own launch record: recorded through RoleFor, so an agent's launch (by) records no role whatever it asked for, and,
    // as FleetGrantLaunch sends none, no session role either (r5080630975) unless the agent asked for one-shot. bound is its process.
    FleetStopCommands ChiefHandler(string? asked = "chief", string? by = null, List<string>? logs = null,
        Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>>? remote = null, Func<int, ProcessAncestry>? ancestry = null,
        string? sessionRole = null, SessionProcess? bound = null, bool pendingElsewhere = false)
    {
        var record = new LaunchProvenance(ChiefProvenance, _ => { });
        // Another headless launch whose keeper has not named its session yet (r5082045160).
        if (pendingElsewhere) { record.Preparing(Guid.NewGuid(), "", "fleet", headless: true); }
        var request = Guid.NewGuid();
        record.Preparing(request, chiefSession, null, record.RoleFor(asked, by), depth: by is null ? 0 : 1,
            sessionRole: by is null ? null : sessionRole, agentOrigin: by is not null);
        record.Bound(request, chiefSession, bound ?? new(100, started));
        var launcher = new LaunchService(deliveryGate, source, probe, injector, null!, null!, null!,
            new() { CopilotHome = f.CopilotHome, ClaudeHome = f.Root, CodexHome = f.Root, ProvenanceFile = ChiefProvenance });
        return Provenance((_, _) => false, launcher: launcher, logs: logs, remote: remote, ancestry: ancestry);
    }
    // A host-launched session's own credential: read+reply, the scope its launch gave it; adoption is refused for it.
    AgentCredential ChiefCaller(int depth = 0, int pid = 100) => credentials.Check(credentials.Mint(chiefSession, "person-launch", pid, started,
        AgentProtocol.ScopeReadReply, depth, depth == 0 ? [] : ["s57"]), new([new PeerProcess(pid, started, "agent.exe")], true)).Accepted!;
    void ChiefRole(string? role, bool restrictions = true)
    {
        var path = Path.Combine(Folder, HostSettings.FileName);
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        var agents = root["agents"]!.AsObject();
        agents.Remove("chiefRole");
        if (role is not null) { agents["chiefRole"] = role; }
        if (restrictions) { agents["restrictions"] = "on"; }
        File.WriteAllText(path, root.ToJsonString());
    }
    JsonElement EndBody(string? target = null, bool? chiefOverride = null) =>
        JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, target, chiefOverride), ProtocolJson.Options);
    List<AuditCommands.Row> ChiefRows() => [.. GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == "fleet.end.chief-override")];

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, true)]
    public async Task The_chief_at_read_reply_ends_a_session_another_session_started_and_it_is_audited(bool restrictions, bool? flag)
    {
        ChiefRole("chief", restrictions);
        var receipt = await ChiefHandler().HandleAsync(ChiefCaller(), EndBody(chiefOverride: flag));
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, injector.Calls));
        var row = Assert.Single(ChiefRows());
        Assert.Equal((id, "attempted", "chief"), (row.Target, row.Outcome, row.Reason));
    }

    [Theory]
    [InlineData("quality-lead", "chief", false)]  // another lead keeps today's rule
    [InlineData("chief", null, false)]            // this machine names no Chief role
    [InlineData("chief", "chief", true)]          // launched by an agent (S57 -> S58): no role is recorded, so no Chief
    public async Task A_caller_that_is_not_the_chief_is_refused_as_before(string asked, string? chiefRole, bool agentLaunched)
    {
        ChiefRole(chiefRole);
        var logs = new List<string>();
        var handler = ChiefHandler(asked, agentLaunched ? $"agent:{Device}/{Guid.NewGuid()}" : null, logs);
        var receipt = await handler.HandleAsync(ChiefCaller(agentLaunched ? 1 : 0), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal([$"fleet end {id[..8]}: refused policy (caller-scope)"], logs);
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, r => r.Action == "fleet.end.chief-override");
    }

    [Fact]
    public async Task Clearing_the_chief_role_before_dispatch_refuses_an_end_already_admitted()
    {
        ChiefRole("chief");
        control.Before = () => ChiefRole(null);
        var logs = new List<string>();
        var receipt = await ChiefHandler(logs: logs).HandleAsync(ChiefCaller(), EndBody());
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal([$"fleet end {id[..8]}: refused policy (chief-revoked)"], logs);
    }

    // #6860's flag is an assertion again: from anyone but the Chief it is refused, with its own refused row.
    [Fact]
    public async Task The_chief_override_flag_from_a_caller_that_is_not_the_chief_is_refused_and_audited()
    {
        ChiefRole("chief", restrictions: false);
        var logs = new List<string>();
        var receipt = await Provenance((_, _) => false, logs: logs).HandleAsync(caller, EndBody(chiefOverride: true));
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal([$"fleet end {id[..8]}: refused policy (chief-override)"], logs);
        Assert.Equal("refused", Assert.Single(ChiefRows()).Outcome);
    }

    [Fact]
    public async Task The_chief_sends_an_end_to_another_host_of_the_account_and_it_is_audited_first()
    {
        ChiefRole("chief");
        FleetStopInput? sent = null;
        var receipt = await ChiefHandler(remote: (_, input) => { sent = input; return Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 0, "ended", null)); })
            .HandleAsync(ChiefCaller(), EndBody(Peer));
        Assert.Equal(("ended", Peer, 0), (receipt.Outcome, sent?.Target, injector.Calls));
        // Jz-62: the Chief's admission goes with it to the sender (which never puts it on the wire), so a role withdrawn meanwhile refuses.
        Assert.True(sent?.ChiefOverride);
        Assert.Equal((id, "attempted"), (Assert.Single(ChiefRows()).Target, ChiefRows()[0].Outcome));
    }

    // Jz-5u: this machine's own veto (agents off, launch off, read-only) refuses an end before it is sent to another host, Chief or not.
    [Theory]
    [InlineData("agents", true)]
    [InlineData("launch", true)]
    [InlineData("delivery", true)]
    [InlineData("agents", false)]
    public async Task An_end_for_another_host_is_not_sent_while_this_machine_is_switched_off(string section, bool chief)
    {
        ChiefRole("chief", restrictions: false);
        var path = Path.Combine(Folder, HostSettings.FileName);
        var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        if (root[section] is not JsonObject part) { root[section] = part = []; }
        part[section == "delivery" ? "readOnly" : "enabled"] = section == "delivery";
        File.WriteAllText(path, root.ToJsonString());
        var sent = 0;
        Task<FleetStopReceipt> Remote(AgentCredential _, FleetStopInput input) { sent++; return Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 0, "ended", null)); }
        var receipt = chief ? await ChiefHandler(remote: Remote).HandleAsync(ChiefCaller(), EndBody(Peer))
            : await Provenance((_, _) => false, remote: Remote).HandleAsync(caller, EndBody(Peer));
        Assert.Equal(("refused", "kill-switch", 0), (receipt.Outcome, receipt.Reason, sent));
    }

    // Jz-5u: the sender reads that veto again once the key is made, so a machine switched off meanwhile signs and sends nothing.
    [Fact]
    public async Task A_machine_switched_off_while_the_end_is_signed_sends_nothing()
    {
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var asked = 0;
        var sent = 0;
        var receipt = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true))
            .SendEndAsync(ChiefCaller(), input, () => true, default, () => false, machine: () => asked++ == 0, admittedChief: true);
        Assert.Equal(("kill-switch", 0), (receipt.Reason, sent));
    }

    // Jz-6D: the Chief's role is read again after the envelope is sealed, so a role withdrawn while sealing sends nothing.
    [Fact]
    public async Task A_chief_withdrawn_while_the_end_is_sealed_sends_nothing()
    {
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var asked = 0;
        var sent = 0;
        var receipt = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true))
            .SendEndAsync(ChiefCaller(depth: 1), input, () => asked++ < 2, default, () => false, admittedChief: true);
        Assert.Equal(("policy", 0), (receipt.Reason, sent));
    }

    // Jz-62: an end admitted for the Chief is sent only as the Chief's, never under the caller's ordinary standing once the role is gone.
    [Fact]
    public async Task An_end_admitted_for_the_chief_is_not_sent_as_an_ordinary_one_once_the_role_is_withdrawn()
    {
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var top = credentials.Check(credentials.Mint(chiefSession, "person-launch", 100, started, AgentProtocol.ScopeReadReplyLaunch, 0, []),
            new([new PeerProcess(100, started, "agent.exe")], true)).Accepted!;
        var sent = 0;
        var receipt = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true))
            .SendEndAsync(top, input, () => false, default, () => false, admittedChief: true);
        Assert.Equal(("policy", 0), (receipt.Reason, sent));
    }

    // #10511 (r5081108048): an end not admitted for the Chief is never promoted to one by a role set meanwhile; it keeps the caller's own standing.
    [Fact]
    public async Task An_end_not_admitted_for_the_chief_is_not_sent_as_the_chiefs_when_the_role_is_set_meanwhile()
    {
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var sent = 0;
        var receipt = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true))
            .SendEndAsync(ChiefCaller(depth: 1), input, () => true, default, () => false);
        Assert.Equal(("policy", 0), (receipt.Reason, sent));
    }

    // Jz-6U: a headless Chief's credential is rooted at its keeper, while its launch recorded the copilot --acp runtime the keeper started;
    // that runtime counts only when its own ancestry proves the keeper (ReplyMarkers.ProvenIncarnation, #7509).
    [Theory]
    [InlineData(50, "ended")]
    [InlineData(60, "policy")]
    public async Task A_headless_chief_is_the_chief_through_the_runtime_its_keeper_started(int parent, string expected)
    {
        ChiefRole("chief");
        var prior = source.Binding;
        source.Binding = s => s == chiefSession ? new(100, started) : prior(s);
        var keeper = credentials.Check(credentials.Mint(chiefSession, "h" + Guid.NewGuid().ToString("N"), 50, started, AgentProtocol.ScopeReadReply, 0, []),
            new([new PeerProcess(50, started, "agent-bridge-host.exe")], true)).Accepted!;
        var receipt = await ChiefHandler(ancestry: _ => new([new(100, started, "copilot.exe"), new(parent, started, "agent-bridge-host.exe")], true))
            .HandleAsync(keeper, EndBody());
        Assert.Equal(expected, receipt.Reason ?? receipt.Outcome);
    }

    // A batch end by record is refused before reserving for a caller below read+reply+launch (#10240, #10262), but not for the Chief.
    [Theory]
    [InlineData("chief", 1)]
    [InlineData(null, 0)]
    public async Task The_chief_ends_by_record_in_a_batch_too(string? chiefRole, int calls)
    {
        ChiefRole(chiefRole);
        var receipt = await ChiefHandler().HandleBatchAsync(ChiefCaller(), new(Guid.NewGuid(), Guid.Empty, [id]));
        Assert.Equal((chiefRole is null ? "caller" : null, calls), (receipt.Reason, injector.Calls));
    }

    // The sending host admits a caller below read+reply+launch only while it is still the Chief, checked before signing and after.
    [Theory]
    [InlineData(true, true, "ended", 1)]
    [InlineData(false, false, "policy", 0)]
    [InlineData(true, false, "policy", 0)]
    public async Task A_remote_end_from_the_chief_is_sent_only_while_it_is_still_the_chief(bool before, bool after, string expected, int sends)
    {
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var asked = 0;
        var sent = 0;
        var receipt = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true))
            .SendEndAsync(ChiefCaller(depth: 1), input, () => asked++ == 0 ? before : after, default, () => false, admittedChief: true);
        Assert.Equal((expected, sends), (receipt.Reason ?? receipt.Outcome, sent));
    }

    // A remote end is judged by the receiving host's own account: a subject of another account is refused, Chief or not.
    [Fact]
    public async Task A_remote_end_from_another_account_is_refused()
    {
        var receipt = await Provenance((_, _) => false).HandleRemoteAsync(GrantRemote() with { Account = "999" },
            JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Device), ProtocolJson.Options));
        Assert.Equal(("refused", 0), (receipt.Outcome, injector.Calls));
    }
}
