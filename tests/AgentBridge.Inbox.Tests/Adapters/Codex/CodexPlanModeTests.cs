using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;

// X4, first part: what a keeper needs of the Codex adapter. Its session id, a negotiation that cannot wait for ever, and Plan mode
// as an explicit choice (owner-approved Dec 16, default off). The Plan-mode wire is the app-server's experimental API, as read
// from its generated schema and run live that day; the server here is played in memory.
public sealed class CodexPlanModeTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<string> NextLine() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Reply(string request, string result) => toClient.Writer.TryWrite($$"""{"id":{{JsonDocument.Parse(request).RootElement.GetProperty("id").GetInt64()}},"result":""" + result + "}");
    }
    readonly FakeServer server = new();

    static Envelope Env(string text) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;

    // Negotiates against the fake and starts one turn: the three lines the adapter wrote that matter here.
    async Task<(string Initialize, string ThreadStart, string TurnStart)> Wire(CodexAppServerAdapter adapter, string thread = """{"thread":{"id":"thr_1"},"model":"gpt-server"}""")
    {
        var negotiate = adapter.NegotiateAsync(default);
        var initialize = await server.NextLine();
        server.Reply(initialize, """{"userAgent":"codex"}""");
        await server.NextLine();
        var threadStart = await server.NextLine();
        server.Reply(threadStart, thread);
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        var turnStart = await server.NextLine();
        server.Reply(turnStart, """{"turn":{"id":"turn_1"}}""");
        await send;
        return (initialize, threadStart, turnStart);
    }

    [Fact]
    public async Task By_default_nothing_experimental_is_asked_for_and_the_session_is_the_thread()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work");
        Assert.Null(adapter.SessionId);

        var (initialize, threadStart, turnStart) = await Wire(adapter);

        Assert.Equal("""{"id":0,"method":"initialize","params":{"clientInfo":{"name":"agent_bridge","title":"Agent Bridge","version":"1"}}}""", initialize);
        Assert.Equal("""{"id":1,"method":"thread/start","params":{"cwd":"C:\\work"}}""", threadStart);
        Assert.Equal("""{"id":2,"method":"turn/start","params":{"threadId":"thr_1","input":[{"type":"text","text":"plan it"}]}}""", turnStart);
        Assert.Equal("thr_1", adapter.SessionId);
    }

    [Fact]
    public async Task Plan_mode_asks_for_the_experimental_api_and_starts_every_turn_in_plan_with_the_threads_own_model()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work", plan: true);

        var (initialize, threadStart, turnStart) = await Wire(adapter);

        Assert.Equal("""{"id":0,"method":"initialize","params":{"clientInfo":{"name":"agent_bridge","title":"Agent Bridge","version":"1"},"capabilities":{"experimentalApi":true}}}""", initialize);
        Assert.Equal("""{"id":1,"method":"thread/start","params":{"cwd":"C:\\work"}}""", threadStart);
        // As the schema names them: the mode, and its settings in snake_case, null meaning the mode's own.
        Assert.Equal("""{"id":2,"method":"turn/start","params":{"threadId":"thr_1","input":[{"type":"text","text":"plan it"}],"collaborationMode":{"mode":"plan","settings":{"model":"gpt-server","reasoning_effort":null,"developer_instructions":null}}}}""", turnStart);
    }

    [Fact]
    public async Task The_launchs_model_is_the_threads_and_the_plans()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work", model: "gpt-chosen", plan: true);

        var (_, threadStart, turnStart) = await Wire(adapter);

        Assert.Equal("""{"id":1,"method":"thread/start","params":{"cwd":"C:\\work","model":"gpt-chosen"}}""", threadStart);
        Assert.Contains("\"settings\":{\"model\":\"gpt-chosen\",", turnStart);
        // A model with no plan is the thread's alone.
        var plain = new CodexPlanModeTests();
        var (_, plainThread, plainTurn) = await plain.Wire(new CodexAppServerAdapter(new CodexClient(plain.server), @"C:\work", model: "gpt-chosen"));
        Assert.Contains("\"model\":\"gpt-chosen\"", plainThread);
        Assert.DoesNotContain("collaborationMode", plainTurn);
    }

    // #8457: the launch's effort is on every turn/start (the schema's TurnStartParams.effort), and in Plan mode the mode's own too.
    [Fact]
    public async Task The_launchs_effort_is_the_turns_and_the_plans()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work", model: "gpt-chosen", effort: "high");

        var (_, threadStart, turnStart) = await Wire(adapter);

        Assert.DoesNotContain("effort", threadStart);
        Assert.Equal("""{"id":2,"method":"turn/start","params":{"threadId":"thr_1","input":[{"type":"text","text":"plan it"}],"effort":"high"}}""", turnStart);
        var planning = new CodexPlanModeTests();
        var (_, _, planTurn) = await planning.Wire(new CodexAppServerAdapter(new CodexClient(planning.server), @"C:\work", model: "gpt-chosen", plan: true, effort: "high"));
        Assert.Contains("\"settings\":{\"model\":\"gpt-chosen\",\"reasoning_effort\":\"high\",", planTurn);
        Assert.EndsWith(",\"effort\":\"high\"}}", planTurn);
    }

    // The launch's permissions reach Codex as the thread's approval policy (CodexPermissions.Policy), and only when given.
    [Fact]
    public async Task The_approval_policy_is_the_threads()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work", approvalPolicy: "never");

        var (_, threadStart, turnStart) = await Wire(adapter);

        Assert.Equal("""{"id":1,"method":"thread/start","params":{"cwd":"C:\\work","approvalPolicy":"never"}}""", threadStart);
        Assert.DoesNotContain("approvalPolicy", turnStart);
    }

    // A session launched to plan must not quietly run in Default mode.
    [Fact]
    public async Task Plan_mode_with_no_model_to_name_fails_the_negotiation_and_no_turn_is_ever_started()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work", plan: true);
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.NextLine(), """{"userAgent":"codex"}""");
        await server.NextLine();
        server.Reply(await server.NextLine(), """{"thread":{"id":"thr_1"}}""");

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => negotiate);

        Assert.Equal("codex:plan-mode-needs-a-model", failure.Message);
        Assert.Null(adapter.SessionId);
        var refused = await adapter.SendAsync(Env("plan it"), default);
        Assert.Equal((Outcome.Refused, "codex:not-negotiated"), (refused.Outcome, refused.Reason));
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task A_server_that_never_answers_fails_the_negotiation_within_its_bound()
    {
        var adapter = new CodexAppServerAdapter(new CodexClient(server), @"C:\work") { NegotiateWithin = TimeSpan.FromMilliseconds(150) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.NegotiateAsync(default).WaitAsync(TimeSpan.FromSeconds(5)));

        Assert.Null(adapter.SessionId);
    }
}