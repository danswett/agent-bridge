using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// #2908: a session ends only itself, from its own running process, never as a lead, and only once this host's
// audit shows a report it sent was delivered; the stop is the audited one, intent row first.
public sealed partial class FleetStopTests
{
    AgentCredential Self(int pid = 700)
    {
        var token = credentials.Mint(id, "self-launch", pid, started, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        return credentials.Check(token, new([new PeerProcess(pid, started, "agent.exe")], true)).Accepted!;
    }
    string Delivered(AgentCredential from, string outcome = "delivered", string? profile = null)
    {
        var receipt = Guid.NewGuid().ToString();
        Assert.True(new AgentAuditLog(profile ?? Folder).Append(new AgentAuditEntry("out", Guid.NewGuid().ToString(), credentials.PrincipalOf(from), [],
            LiteAgentSend.Op, $"{Device}/agent_bridge_0123456789abcdef", outcome) { Relay = receipt }));
        return receipt;
    }
    async Task<(string Outcome, string? Reason)> EndSelf(AgentCredential who, object data, AgentAuditLog? audit = null, SessionService? service = null)
    {
        var channel = new Chan();
        credentials.Accept(channel, who);
        var handle = LocalApi.Handler(service ?? sessions, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")),
            credentials: credentials, audit: audit ?? new AgentAuditLog(Folder));
        var json = JsonSerializer.SerializeToElement(await handle(channel, EndSelfCommand.Op, data as JsonElement? ?? JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options);
        return (json.GetProperty("outcome").GetString()!, json.TryGetProperty("reason", out var r) ? r.GetString() : null);
    }
    StopRow[] StopRows() => [.. GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop).Select(r => new StopRow(r.Gate!.Phase, r.Gate.ActorKind, r.Principal))];
    sealed record StopRow(string Phase, string Actor, string Principal);

    [Fact]
    public async Task A_session_with_a_delivered_report_ends_itself_after_its_intent_row()
    {
        var self = Self();
        var (outcome, _) = await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt = Delivered(self) });
        Assert.Equal("ended", outcome);
        Assert.True(injector.Calls > 0 || control.Exited);
        var rows = StopRows();
        Assert.Equal(["intent", "terminal"], rows.Select(r => r.Phase));
        Assert.All(rows, r => Assert.Equal(("agent", credentials.PrincipalOf(self)), (r.Actor, r.Principal)));
    }

    [Fact]
    public async Task Naming_another_session_is_refused_as_spoofed()
    {
        var self = Self();
        var (outcome, reason) = await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt = Delivered(self), session = Guid.NewGuid().ToString() });
        Assert.Equal(("refused", true), (outcome, reason!.Contains("only itself")));
        Assert.Equal(0, injector.Calls);
        Assert.Empty(StopRows());
    }

    [Fact]
    public async Task A_credential_from_another_process_is_refused()
    {
        var other = Self(pid: 701);
        var (outcome, _) = await EndSelf(other, new { request = Guid.NewGuid().ToString(), receipt = Delivered(other) });
        Assert.Equal("refused", outcome);
        Assert.Equal(0, injector.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unknown")]
    [InlineData("other-principal")]
    [InlineData("not-delivered")]
    [InlineData("extra-field")]
    public async Task Without_a_verified_delivered_receipt_nothing_ends(string shape)
    {
        var self = Self();
        object data = shape switch
        {
            "missing" => new { request = Guid.NewGuid().ToString() },
            "unknown" => new { request = Guid.NewGuid().ToString(), receipt = Guid.NewGuid().ToString() },
            "other-principal" => new { request = Guid.NewGuid().ToString(), receipt = Delivered(caller) },
            "not-delivered" => new { request = Guid.NewGuid().ToString(), receipt = Delivered(self, "unconfirmed") },
            _ => new { request = Guid.NewGuid().ToString(), receipt = Delivered(self), force = "yes" },
        };
        var (outcome, _) = await EndSelf(self, data);
        Assert.Equal("refused", outcome);
        Assert.Equal(0, injector.Calls);
        Assert.Empty(StopRows());
    }

    [Theory]
    [InlineData("role")]
    [InlineData("sessionRole")]
    [InlineData("unreadable")]
    [InlineData("conflict")]
    public async Task A_lead_never_ends_itself(string how)
    {
        var self = Self();
        var lead = new SessionService(source, new(Device, "fixture", "windows", "1"), stops: stops, launcher: new Roles(how));
        var (outcome, _) = await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt = Delivered(self) }, service: lead);
        Assert.Equal("refused", outcome);
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task An_unwritable_intent_row_or_a_reused_request_ends_nothing()
    {
        var self = Self();
        var receipt = Delivered(self);
        var broken = new AgentAuditLog(Folder) { OpenAppendStream = (_, _) => throw new IOException("fixture") };
        Assert.Equal("refused", (await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt }, broken)).Outcome);
        var reused = Guid.NewGuid();
        Assert.True(new AgentAuditLog(Folder).Append(Row(reused, "intent", "attempted")));
        Assert.Equal("refused", (await EndSelf(self, new { request = reused.ToString(), receipt })).Outcome);
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task A_value_that_is_not_a_valid_string_is_refused_not_thrown()
    {
        var self = Self();
        var receipt = Delivered(self);
        foreach (var field in new[] { "request", "receipt", "session", "confirm" })
        {
            var values = new Dictionary<string, string> { ["request"] = $"\"{Guid.NewGuid()}\"", ["receipt"] = $"\"{receipt}\"", [field] = "\"\\ud800\"" };
            var data = JsonDocument.Parse("{" + string.Join(",", values.Select(v => $"\"{v.Key}\":{v.Value}")) + "}").RootElement;
            Assert.Equal("refused", (await EndSelf(self, data)).Outcome);
        }
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task A_credential_revoked_after_the_checks_ends_nothing()
    {
        var self = Self();
        var receipt = Delivered(self);
        var reads = 0;
        source.Binding = _ =>
        {
            if (++reads > 1) { credentials.RevokeSession(id, "fixture"); }
            return new(700, started);
        };
        Assert.Equal("refused", (await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt })).Outcome);
        Assert.Equal(0, injector.Calls);
        Assert.Equal(0, control.Terminations);
    }

    [Theory]
    [InlineData("typing")]
    [InlineData("graceful-wait")]
    public async Task A_credential_revoked_while_the_stop_waits_types_or_terminates_nothing_more(string window)
    {
        var self = Self();
        var receipt = Delivered(self);
        if (window == "typing") { injector.BeforeSlot = () => { credentials.RevokeSession(id, "fixture"); return Task.CompletedTask; }; }
        else { control.ExitOnTyping = false; control.BeforeWait = () => credentials.RevokeSession(id, "fixture"); }
        Assert.Equal("refused", (await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt })).Outcome);
        Assert.Equal((window == "typing" ? 0 : 1, 0), (injector.Calls, control.Terminations));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Delivery_proven_only_by_unanchored_or_adopted_history_ends_nothing(bool adopted)
    {
        var self = Self();
        var profile = Path.Combine(f.Root, "legacy");
        Directory.CreateDirectory(profile);
        var receipt = Delivered(self, profile: profile);
        if (adopted) { Assert.True(new AgentAuditLog(profile).Append(Row(Guid.NewGuid(), "intent", "attempted"))); }
        Assert.Equal("refused", (await EndSelf(self, new { request = Guid.NewGuid().ToString(), receipt }, new AgentAuditLog(profile))).Outcome);
        Assert.Equal(0, injector.Calls);
    }

    sealed class Roles(string how) : ISessionLauncher
    {
        public bool Available => false;
        public bool MayBeLead(string session) => how == "conflict";
        public string? LaunchRole(string session) => how switch { "role" => "chief", "unreadable" => throw new InvalidOperationException("fixture"), _ => null };
        public string? SessionRoleOf(string session, SessionProcess? process) => how == "sessionRole" ? SessionRoles.Lead : null;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
