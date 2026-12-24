using System.Text.Json;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Tests.Adapters;
using Xunit;
using static ClaudeClientTests;

// The adapter against the shared adapter conformance. The peer names every written message "queued" at once, as the runtime does.
public sealed class ClaudeStreamJsonConformanceTests : AdapterConformance
{
    readonly FakeClaude claude = new() { QueuesAtOnce = true };
    readonly ClaudeStreamJsonAdapter adapter;
    public ClaudeStreamJsonConformanceTests() => adapter = new(new ClaudeClient(claude), Session);
    protected override IInboxAdapter Adapter => adapter;
    protected override async Task<Negotiation> ReadyAsync()
    {
        var negotiate = adapter.NegotiateAsync(default);
        claude.Answer(await claude.Next());
        return await negotiate.WaitAsync(Within);
    }
    protected override async Task<object> ReceivedAsync(string text)
    {
        var m = JsonDocument.Parse(await claude.Next()).RootElement;
        Assert.Equal(text, m.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString());
        claude.Lifecycle(m.GetProperty("uuid").GetString()!, "started");
        return m.GetProperty("uuid").GetString()!;
    }
    protected override void EndTurn(object turn) => claude.Result("success", [(string)turn]);
    protected override void LoseTransport() => claude.Close();
    protected override void Exit() => adapter.ProcessExited();
    protected override Task<bool> SilentAsync() => claude.Silent();
}
