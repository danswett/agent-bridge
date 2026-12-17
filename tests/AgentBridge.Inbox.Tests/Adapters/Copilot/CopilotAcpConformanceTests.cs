using System.Text.Json;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;

namespace AgentBridge.Inbox.Tests.Adapters.Copilot;

// The Copilot ACP adapter against the shared adapter conformance, over the in-memory ACP agent of CopilotAcpAdapterTests.
public sealed class CopilotAcpConformanceTests : AdapterConformance
{
    readonly CopilotAcpAdapterTests.FakeAgent agent = new();
    readonly CopilotAcpAdapter adapter;

    public CopilotAcpConformanceTests() => adapter = new(new AcpClient(agent), @"C:\work");

    protected override IInboxAdapter Adapter => adapter;

    protected override async Task<Negotiation> ReadyAsync()
    {
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        return await negotiate;
    }

    protected override async Task<object> ReceivedAsync(string text)
    {
        var prompt = await agent.Next();
        Assert.Equal(("session/prompt", text), (prompt.GetProperty("method").GetString(),
            prompt.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()));
        return prompt;
    }

    protected override void EndTurn(object turn) => agent.Reply((JsonElement)turn, """{"stopReason":"end_turn"}""");
    protected override void LoseTransport() => agent.Close();
    protected override void Exit() => adapter.ProcessExited();
    protected override Task<bool> SilentAsync() => agent.Silent();
}
