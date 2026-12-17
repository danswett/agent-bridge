using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #5412: the sending host refuses a seventh agent.send a minute from one caller to one session as senderRate, before anything leaves it.
public sealed class LiteSendLimitsTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ablimit-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    readonly AgentCredentials store;
    readonly Sender inner = new();
    DateTimeOffset now = Started;

    public LiteSendLimitsTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    static AgentCredential Caller(string session) =>
        new("id-" + session, session, "launch", 100, Started, AgentProtocol.ScopeRead, 0, [], Started, Started.AddHours(1));

    static LiteSendInput To(string session, string machine = "33333333333333333333333333333333") => new(machine, session, "hi");

    [Fact]
    public async Task A_seventh_send_a_minute_to_one_pair_is_refused_without_reaching_the_sender()
    {
        var limited = new LiteSendLimits(inner, store, () => now);
        var caller = Caller("sess-1");
        for (var i = 0; i < 6; i++) { Assert.Equal(LiteKind.Delivered, (await limited.SendAsync(caller, To("agent_bridge_0123456789abcdef"), default)).Kind); }
        var refused = await limited.SendAsync(caller, To("agent_bridge_0123456789abcdef"), default);
        Assert.Equal(LiteKind.Refused, refused.Kind);
        Assert.Equal("senderRate", refused.Code);
        // Refused here, before anything left: an expects-reply send must read it as refused, not unconfirmed.
        Assert.True(refused.NothingSent);
        Assert.True(Guid.TryParseExact(refused.Request, "D", out var id) && id != Guid.Empty);
        Assert.Equal(6, inner.Calls.Count);

        // #7151: that execution's full id is the same target, so it shares the window.
        Assert.Equal("senderRate", (await limited.SendAsync(caller, To("01234567-89ab-cdef-0123-456789abcdef"), default)).Code);
        Assert.Equal(6, inner.Calls.Count);
        // Other sessions, the same session on another device and other callers keep their own windows.
        Assert.Equal(LiteKind.Delivered, (await limited.SendAsync(caller, To("agent_bridge_fedcba9876543210"), default)).Kind);
        Assert.Equal(LiteKind.Delivered, (await limited.SendAsync(caller, To("agent_bridge_0123456789abcdef", new string('4', 32)), default)).Kind);
        Assert.Equal(LiteKind.Delivered, (await limited.SendAsync(Caller("sess-2"), To("agent_bridge_0123456789abcdef"), default)).Kind);

        now = Started.AddSeconds(59);
        Assert.Equal("senderRate", (await limited.SendAsync(caller, To("agent_bridge_0123456789abcdef"), default)).Code);
        now = Started.AddSeconds(60);
        Assert.Equal(LiteKind.Delivered, (await limited.SendAsync(caller, To("agent_bridge_0123456789abcdef"), default)).Kind);
    }

    [Fact]
    public async Task A_senderRate_refusal_echoes_the_callers_request_id()
    {
        var limited = new LiteSendLimits(inner, store, () => now);
        var caller = Caller("sess-1");
        var request = Guid.NewGuid().ToString("D");
        var send = To("agent_bridge_0123456789abcdef") with { Request = request };
        for (var i = 0; i < 6; i++) { await limited.SendAsync(caller, send, default); }
        var refused = await limited.SendAsync(caller, send, default);
        Assert.Equal(("senderRate", request), (refused.Code, refused.Request));
    }

    [Fact]
    public async Task Busy_refusals_count_as_attempts()
    {
        inner.Next = new(LiteKind.Refused, "busy", Guid.NewGuid().ToString("D"));
        var limited = new LiteSendLimits(inner, store, () => now);
        for (var i = 0; i < 6; i++) { Assert.Equal("busy", (await limited.SendAsync(Caller("sess-1"), To("agent_bridge_0123456789abcdef"), default)).Code); }
        Assert.Equal("senderRate", (await limited.SendAsync(Caller("sess-1"), To("agent_bridge_0123456789abcdef"), default)).Code);
        Assert.Equal(6, inner.Calls.Count);
    }

    [Fact]
    public async Task Through_the_local_api_the_seventh_send_is_refused_and_audited()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead);
        var channel = new Chan();
        store.Accept(channel, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        var audit = new AgentAuditLog(root);
        var handler = LocalApi.Handler(null!, null!, null!, credentials: store, lite: inner, audit: audit);
        var body = JsonDocument.Parse("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"hi"}""").RootElement;
        for (var i = 0; i < 6; i++) { Assert.Equal("delivered", Assert.IsType<LiteSendReply>(await handler(channel, LiteAgentSend.Op, body)).Outcome); }
        var refused = Assert.IsType<LiteSendReply>(await handler(channel, LiteAgentSend.Op, body));
        Assert.Equal(("refused", "senderRate"), (refused.Outcome, refused.Code));
        Assert.Equal(6, inner.Calls.Count);
        var lines = Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName)).SelectMany(File.ReadAllLines).ToArray();
        Assert.Contains(lines, l => l.Contains("refused", StringComparison.Ordinal));
    }

    sealed class Sender : ILiteSender
    {
        public List<(AgentCredential Caller, LiteSendInput Input)> Calls { get; } = [];
        public LiteOutcome Next { get; set; } = new(LiteKind.Delivered, null, Guid.NewGuid().ToString("D"));
        public Task<LiteOutcome> SendAsync(AgentCredential caller, LiteSendInput input, CancellationToken ct) { Calls.Add((caller, input)); return Task.FromResult(Next); }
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
}
