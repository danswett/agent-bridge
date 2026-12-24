using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// Chief S53: a person-started coordinator claims its own catalog role's seat from inside the session (fleet.seat-claim).
public sealed class RoleSeatSelfClaimTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abseat-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    readonly AgentCredentials store;
    readonly Seats seats = new();
    static readonly FleetRole Chief = new("chief", "lead", "copilot", [new("claude-opus-5.5")], null, null);

    public RoleSeatSelfClaimTests() { Directory.CreateDirectory(root); store = new AgentCredentials(root, "machine1"); }
    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class Seats : IRoleSeatClient
    {
        public readonly List<(string Role, string Class, string Session, string Activation)> Claims = [];
        public string? Error;
        public Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default)
        { Claims.Add((roleName, roleClass, sessionId, activationId)); return Task.FromResult(new SeatClaim(Error, RoleSeatId.For(roleName), Error is null ? 4 : 0)); }
        public Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatList> ReadAllAsync(CancellationToken ct = default) => throw new NotSupportedException();
        public Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
    }

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    Chan Hello(string scope, string session = "sess-1", int pid = 100)
    {
        var chan = new Chan();
        var token = store.Mint(session, "launch-" + session, pid, Started, scope);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(pid, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    RoleSeatSelfClaim Op() => new(store, seats, () => [Chief], new AgentAuditLog(root));

    static JsonElement Body(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public async Task A_session_claims_its_own_seat_with_the_catalog_kind_and_keeps_its_activation()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var op = Op();
        var chan = Hello(AgentProtocol.ScopeReadReply);

        var claimed = JsonSerializer.SerializeToElement(await op.HandleAsync(chan, Body(new { role = "Chief" })));
        await op.HandleAsync(chan, Body(new { role = "chief" }));

        Assert.Equal((RoleSeatId.For("chief"), 4, "lead"), (claimed.GetProperty("roleId").GetString(), claimed.GetProperty("epoch").GetInt32(), claimed.GetProperty("roleClass").GetString()));
        Assert.Equal(2, seats.Claims.Count);
        Assert.All(seats.Claims, c => Assert.Equal(("chief", "lead", "sess-1"), (c.Role, c.Class, c.Session)));
        // Claiming again re-adopts its own binding rather than meeting it as another holder.
        Assert.Equal(seats.Claims[0].Activation, seats.Claims[1].Activation);
        Assert.True(Guid.TryParseExact(seats.Claims[0].Activation, "D", out _));
    }

    [Fact]
    public async Task A_claim_without_a_reply_credential_or_a_catalog_role_never_reaches_the_seat()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var op = Op();
        var reply = Hello(AgentProtocol.ScopeReadReply);
        var cases = new (Chan Chan, object Data, string Says)[]
        {
            (new Chan(), new { role = "chief" }, "is for a session's own agent connection"),
            (Hello(AgentProtocol.ScopeRead, "sess-2", 200), new { role = "chief" }, "needs at least 'read+reply'"),
            (reply, new { role = "lane-ci" }, "role lane-ci is not in this host's role catalog"),
            (reply, new { role = "not a role" }, "needs one catalog role name"),
            (reply, new { role = "chief", sessionId = "sess-2" }, "needs one catalog role name"),
        };
        foreach (var (chan, data, says) in cases)
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(chan, Body(data)));
            Assert.StartsWith("refused: fleet.seat-claim", refused.Message);
            Assert.Contains(says, refused.Message);
        }
        Assert.Empty(seats.Claims);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => new RoleSeatSelfClaim(store, null, () => [Chief]).HandleAsync(reply, Body(new { role = "chief" })));
        Assert.Equal("refused: fleet.seat-claim isn't available on this host", none.Message);
    }

    [Fact]
    public async Task A_seat_another_session_holds_is_refused_with_the_relay_code()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        seats.Error = "held";

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Op().HandleAsync(Hello(AgentProtocol.ScopeReadReply), Body(new { role = "chief" })));

        Assert.Equal("refused: fleet.seat-claim role chief: seat held", refused.Message);
    }

    [Fact]
    public async Task The_command_says_hello_with_the_session_token_then_claims_the_role()
    {
        var calls = new List<(string Op, string Data)>();
        Task<JsonElement> Request(string op, object? data)
        {
            calls.Add((op, JsonSerializer.Serialize(data, ProtocolJson.Options)));
            return Task.FromResult(op == RoleSeatSelfClaim.Op ? Body(new { role = "chief", roleClass = "lead", roleId = RoleSeatId.For("chief"), epoch = 4 }) : Body(new { }));
        }
        var output = new StringWriter();
        var error = new StringWriter();

        Assert.Equal(5, await SeatClaimCommands.ExecuteAsync("chief", output, error, null, Request));
        Assert.Contains("no session credential in AGENT_BRIDGE_TOKEN", error.ToString());
        calls.Clear();
        Assert.Equal(0, await SeatClaimCommands.ExecuteAsync("chief", output, error, "tok", Request));

        Assert.Equal([Ops.Hello, AgentProtocol.Hello, RoleSeatSelfClaim.Op], calls.Select(c => c.Op));
        Assert.Equal("""{"role":"chief"}""", calls[2].Data);
        Assert.Contains("holds the chief seat (lead), epoch 4", output.ToString());
        Assert.Equal(2, await SeatClaimCommands.RunAsync(["agents", "claim-seat", "--role", "not a role"], root, output, error));
    }
}
