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

    // The Chief's own launch record: recorded through RoleFor, so an agent's launch (by) records no role whatever it asked for.
    FleetStopCommands ChiefHandler(string? asked = "chief", string? by = null, List<string>? logs = null,
        Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>>? remote = null)
    {
        var record = new LaunchProvenance(ChiefProvenance, _ => { });
        var request = Guid.NewGuid();
        // An agent's launch is a lead too (S57 -> S58), but records no role whatever it asked for.
        record.Preparing(request, chiefSession, null, record.RoleFor(asked, by), depth: by is null ? 0 : 1,
            sessionRole: by is null ? null : SessionRoles.Lead, agentOrigin: by is not null);
        record.Bound(request, chiefSession, new(100, started));
        var launcher = new LaunchService(deliveryGate, source, probe, injector, null!, null!, null!,
            new() { CopilotHome = f.CopilotHome, ClaudeHome = f.Root, CodexHome = f.Root, ProvenanceFile = ChiefProvenance });
        return Provenance((_, _) => false, launcher: launcher, logs: logs, remote: remote);
    }
    // A host-launched session's own credential: read+reply, the scope its launch gave it; adoption is refused for it.
    AgentCredential ChiefCaller(int depth = 0) => credentials.Check(credentials.Mint(chiefSession, "person-launch", 100, started,
        AgentProtocol.ScopeReadReply, depth, depth == 0 ? [] : ["s57"]), new([new PeerProcess(100, started, "agent.exe")], true)).Accepted!;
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
        Assert.Equal((id, "attempted"), (Assert.Single(ChiefRows()).Target, ChiefRows()[0].Outcome));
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
            .SendEndAsync(ChiefCaller(depth: 1), input, () => asked++ == 0 ? before : after, default, () => false);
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
