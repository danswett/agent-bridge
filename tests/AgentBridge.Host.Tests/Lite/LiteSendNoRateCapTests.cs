using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// #6402 (M-F08, Phase 1): the sending host has no agent.send rate refusal. Seven senders, or seven sends from one caller to one session
// within a minute, all reach the sender; bounded concurrency and durable custody, not a policy rate, protect real resources.
public sealed class LiteSendNoRateCapTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abnorate-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);
    readonly AgentCredentials store;
    readonly Sender inner = new();

    public LiteSendNoRateCapTests()
    {
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    Chan Accepted(string session)
    {
        var token = store.Mint(session, "launch-" + session, 100, Started, AgentProtocol.ScopeRead);
        var channel = new Chan();
        store.Accept(channel, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return channel;
    }

    [AgentBridge.Transport.Tests.WindowsFact("agent.send is Windows-only")]
    public async Task Through_the_local_api_seven_sends_to_one_pair_and_seven_senders_to_one_target_all_reach_the_sender()
    {
        var handler = LocalApi.Handler(null!, null!, null!, credentials: store, lite: inner, audit: new AgentAuditLog(root));
        var body = JsonDocument.Parse("""{"machine":"33333333333333333333333333333333","session":"agent_bridge_0123456789abcdef","text":"hi"}""").RootElement;
        var one = Accepted("sess-0");
        for (var i = 0; i < 7; i++) { Assert.Equal("delivered", Assert.IsType<LiteSendReply>(await handler(one, LiteAgentSend.Op, body)).Outcome); }
        for (var i = 1; i <= 7; i++) { Assert.Equal("delivered", Assert.IsType<LiteSendReply>(await handler(Accepted("sess-" + i), LiteAgentSend.Op, body)).Outcome); }
        Assert.Equal(14, inner.Calls.Count);
        Assert.Equal(8, inner.Calls.Select(c => c.Caller.Session).Distinct().Count());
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
