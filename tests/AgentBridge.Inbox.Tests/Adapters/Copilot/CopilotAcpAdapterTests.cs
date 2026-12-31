using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Keeper;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;
using TurnKind = AgentBridge.Protocol.TurnKind;
using UserMessageFrom = AgentBridge.Protocol.UserMessageFrom;

// Plays the ACP agent side in memory with the spec's JSON shapes (https://agentclientprotocol.com/protocol/v1/prompt-turn); never a live runtime.
public sealed class CopilotAcpAdapterTests
{
    // Bounds a wait for a frame or event, never times it: an in-memory frame took over 5 s on a loaded hosted shard (#7522).
    internal static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(1);
    internal sealed class FakeAgent : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public string? DuringPrompt; // turn content delivered and handled while the prompt write is still in progress
        public Action? OnPrompt; // runs once while the next prompt is being written
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (OnPrompt is { } on && line.Contains("\"session/prompt\"")) { OnPrompt = null; on(); }
            if (DuringPrompt is { } kind && line.Contains("\"session/prompt\"")) { Update(kind); Say("""{"jsonrpc":"2.0","method":"_ping"}"""); DuringPrompt = null; }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); } // a line is read only after earlier ones were handled
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)).RootElement;
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(JsonElement request, string result) => Say($$"""{"jsonrpc":"2.0","id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Update(string kind) => Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"KIND","content":{"type":"text","text":"ok"}}}}""".Replace("KIND", kind));
        public void Close() => toClient.Writer.Complete();
        public int Pending => toClient.Reader.Count;
    }
    readonly FakeAgent agent = new();
    CopilotAcpAdapter adapter;
    public CopilotAcpAdapterTests() => adapter = new(new AcpClient(agent), @"C:\work");
    static Envelope Env(string text, Guid? op = null, int pad = 0, MessageClass cls = MessageClass.Normal) => Encoding.UTF8.GetBytes(text + new string('x', pad)) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, cls, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    async Task<Negotiation> Ready(string capabilities = """{"loadSession":true}""", string meta = "{}")
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        Assert.Equal(("initialize", 1), (init.GetProperty("method").GetString(), init.GetProperty("params").GetProperty("protocolVersion").GetInt32()));
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":""" + capabilities + ""","authMethods":[],"_meta":""" + meta + "}");
        var (session, p) = await agent.Next() is var s ? (s, s.GetProperty("params")) : default;
        Assert.Equal(("session/new", @"C:\work", 0), (session.GetProperty("method").GetString(), p.GetProperty("cwd").GetString(), p.GetProperty("mcpServers").GetArrayLength()));
        agent.Reply(session, """{"sessionId":"sess_1"}""");
        return await negotiate;
    }
    // #8288 row 5: the launch's options as the runtime advertises them (configOptions, https://agentclientprotocol.com/protocol/v1/session-config-options).
    static string Option(string id, string current, params string[] values) =>
        $$"""{"id":"{{id}}","name":"{{id}}","type":"select","currentValue":"{{current}}","options":[""" + string.Join(",", values.Select(v => $$"""{"value":"{{v}}","name":"{{v}}"}""")) + "]}";
    static string Configs(params string[] options) => """{"configOptions":[""" + string.Join(",", options) + "]}";
    const string Plan = "https://agentclientprotocol.com/protocol/session-modes#plan", Agent = "https://agentclientprotocol.com/protocol/session-modes#agent";
    async Task<JsonElement> Set(string configId, string value)
    {
        var (set, p) = await agent.Next() is var s ? (s, s.GetProperty("params")) : default;
        Assert.Equal(("session/set_config_option", "sess_1", configId, value), (set.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
            p.GetProperty("configId").GetString(), p.GetProperty("value").GetString()));
        return set;
    }

    // The model goes first and the domain is read again after it: an effort the new model no longer offers is not sent, and a context tier only
    // the new model offers is. A grouped value is found; an option already at its value is not set again; a config_option_update refreshes Config.
    [Fact]
    public async Task A_new_session_gets_the_launch_options_the_runtime_offers_with_the_model_first()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { Options = new("opus", "high", "agent", "long_context") };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        var model = """{"id":"model","name":"Model","type":"select","currentValue":"sonnet","options":[{"group":"g","name":"G","options":[{"value":"sonnet","name":"S"},{"value":"opus","name":"O"}]}]}""";
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(model, Option("reasoning_effort", "medium", "medium", "high"), Option("mode", Agent, Agent, Plan))[1..]);
        agent.Reply(await Set("model", "opus"), Configs(Option("model", "opus", "sonnet", "opus"), Option("mode", Agent, Agent, Plan), Option("contextTier", "default", "default", "long_context")));
        agent.Reply(await Set("contextTier", "long_context"), Configs(Option("contextTier", "long_context", "default", "long_context")));
        await negotiate;
        Assert.Equal("sess_1", adapter.SessionId);
        Assert.Equal(["reasoning_effort=high: acp:config-not-offered"], adapter.ConfigRefusals);
        Assert.Equal("long_context", adapter.Config!.Value[0].GetProperty("currentValue").GetString());
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"config_option_update","configOptions":[""" + Option("mode", Plan, Agent, Plan) + "]}}}");
        await Handled();
        Assert.Equal(Plan, adapter.Config!.Value[0].GetProperty("currentValue").GetString());
        Assert.True(await agent.Silent());
    }

    // Holds negotiation's continuations until opened, so the reader can handle a line read after an answer but before negotiation goes on.
    sealed class HeldContext : SynchronizationContext
    {
        public readonly ManualResetEventSlim Open = new(true);
        public override void Post(SendOrPostCallback d, object? state) => ThreadPool.QueueUserWorkItem(_ =>
        {
            Open.Wait(HangGuard);
            SetSynchronizationContext(this);
            d(state);
        });
    }
    Task<Negotiation> HeldNegotiation(HeldContext held)
    {
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(held);
        try { return adapter.NegotiateAsync(default); }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    }
    // Waits until the reader has handled every line said so far: lines are handled in order, and an elicitation with forms not offered is
    // answered at once, so its answer comes only after those before it (docs/contributor-workflow.md: a signal, not a sleep).
    async Task Handled()
    {
        agent.Say("""{"jsonrpc":"2.0","id":"handled","method":"elicitation/create","params":{"mode":"form"}}""");
        Assert.Equal("handled", (await agent.Next()).GetProperty("id").GetString());
    }
    static string ConfigUpdate(string option) =>
        """{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"config_option_update","configOptions":[""" + option + "]}}}";

    // #8308 thread: a config_option_update read right after session/new answers, before negotiation's continuation runs, is newer than the
    // answer and is kept rather than dropped.
    [Fact]
    public async Task A_config_update_read_before_negotiation_resumes_after_session_new_is_kept()
    {
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        var session = await agent.Next();
        held.Open.Reset();
        agent.Reply(session, """{"sessionId":"sess_1",""" + Configs(Option("mode", Agent, Agent, Plan))[1..]);
        agent.Say(ConfigUpdate(Option("mode", Plan, Agent, Plan)));
        await Handled();
        held.Open.Set();
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal(Plan, adapter.Config!.Value[0].GetProperty("currentValue").GetString());
    }

    // A load replays the session's updates before it answers: those are superseded by the answer.
    [Fact]
    public async Task A_loaded_sessions_replayed_config_is_superseded_by_its_answer()
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1");
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        var load = await agent.Next();
        held.Open.Reset();
        agent.Say(ConfigUpdate(Option("model", "haiku", "haiku", "sonnet", "opus")));
        agent.Reply(load, Configs(Option("model", "sonnet", "haiku", "sonnet", "opus")));
        await Handled();
        held.Open.Set();
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal("sonnet", adapter.Config!.Value[0].GetProperty("currentValue").GetString());
    }

    // One read after the load's answer but before negotiation goes on is newer than the answer, and is kept.
    [Fact]
    public async Task A_config_update_read_after_a_loads_answer_but_before_negotiation_resumes_is_kept()
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1");
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        var load = await agent.Next();
        held.Open.Reset();
        agent.Say(ConfigUpdate(Option("model", "haiku", "haiku", "sonnet", "opus")));
        agent.Reply(load, Configs(Option("model", "sonnet", "haiku", "sonnet", "opus")));
        agent.Say(ConfigUpdate(Option("model", "opus", "haiku", "sonnet", "opus")));
        await Handled();
        held.Open.Set();
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal("opus", adapter.Config!.Value[0].GetProperty("currentValue").GetString());
    }

    // #8308 P2: a config_option_update read after a set's answer but before its continuation runs is newer than that answer; the next option is
    // checked against it, and the answer does not overwrite it.
    [Fact]
    public async Task A_config_update_read_after_a_sets_answer_but_before_negotiation_resumes_is_kept()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { Options = new("opus", "high", null, null) };
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("model", "sonnet", "sonnet", "opus"))[1..]);
        var set = await Set("model", "opus");
        held.Open.Reset();
        agent.Reply(set, Configs(Option("model", "opus", "sonnet", "opus")));
        agent.Say(ConfigUpdate(Option("model", "opus", "sonnet", "opus") + "," + Option("reasoning_effort", "medium", "medium", "high")));
        await Handled();
        held.Open.Set();
        agent.Reply(await Set("reasoning_effort", "high"), Configs(Option("model", "opus", "sonnet", "opus"), Option("reasoning_effort", "high", "medium", "high")));
        await negotiate.WaitAsync(HangGuard);
        Assert.Empty(adapter.ConfigRefusals);
        Assert.Equal("high", adapter.Config!.Value[1].GetProperty("currentValue").GetString());
    }

    // A loaded session gets them too. A value the runtime refuses is recorded once and never retried; a mode is matched by its name; an option
    // the launch did not ask for is never sent.
    [Fact]
    public async Task A_loaded_session_gets_the_launch_options_and_a_refused_one_is_not_retried()
    {
        var logged = new List<string>();
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1") { Options = new(Effort: "xhigh", Mode: "plan"), Log = logged.Add };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        Assert.Equal("session/load", (await agent.Next() is var load ? load : default).GetProperty("method").GetString());
        agent.Reply(load, Configs(Option("model", "sonnet", "sonnet", "opus"), Option("reasoning_effort", "medium", "medium", "xhigh"), Option("mode", Agent, Agent, Plan)));
        var id = (await Set("reasoning_effort", "xhigh")).GetProperty("id").GetInt64();
        agent.Say($$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32603,"message":"not supported for model SECRET-MARKER"}""" + "}");
        agent.Reply(await Set("mode", Plan), Configs(Option("mode", Plan, Agent, Plan)));
        await negotiate;
        Assert.Equal("sess_1", adapter.SessionId);
        // The runtime's error text never reaches the log, only its code (#8308 review).
        Assert.Equal(["reasoning_effort=xhigh: acp:config-refused: code -32603"], adapter.ConfigRefusals);
        Assert.Equal(adapter.ConfigRefusals, logged.Where(l => !l.StartsWith("acp: the runtime did not confirm the read-only", StringComparison.Ordinal))); // #9730 N7a's note is its own test's
        Assert.DoesNotContain(logged, l => l.Contains("SECRET-MARKER", StringComparison.Ordinal));
        Assert.True(await agent.Silent());
    }

    // N7b (#9730): the launch's Permissions choice is mirrored onto the session's allow_all option before anything else is set, and before the
    // first prompt: on for allowAll, off for Ask (a loaded session can carry on from before, which no spawn flag resets).
    [Fact]
    public async Task An_allow_all_launch_turns_allow_all_on_first()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { AllowAll = true, Options = new(Model: "opus") };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("model", "sonnet", "sonnet", "opus"), Option("allow_all", "off", "off", "on"))[1..]);
        agent.Reply(await Set("allow_all", "on"), Configs(Option("model", "sonnet", "sonnet", "opus"), Option("allow_all", "on", "off", "on")));
        agent.Reply(await Set("model", "opus"), Configs(Option("model", "opus", "sonnet", "opus"), Option("allow_all", "on", "off", "on")));
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal("sess_1", adapter.SessionId);
        Assert.Empty(adapter.ConfigRefusals);
    }

    [Fact]
    public async Task An_ask_launch_of_a_loaded_session_turns_allow_all_off_before_any_prompt()
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1") { AllowAll = false };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        agent.Reply(await agent.Next(), Configs(Option("allow_all", "true", "false", "true")));
        agent.Reply(await Set("allow_all", "false"), Configs(Option("allow_all", "false", "false", "true")));
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal("sess_1", adapter.SessionId);
        Assert.True(await agent.Silent());
    }

    // A refused or unanswered set fails the launch: no session is reported and nothing is prompted. An Ask launch whose allow_all has no off value
    // fails without a set; never widened, never left as it was.
    [Theory]
    [InlineData(true, "refused")]
    [InlineData(false, "refused")]
    [InlineData(false, "no-off")]
    [InlineData(false, "timeout")]
    public async Task A_launch_whose_allow_all_cannot_be_matched_fails_before_any_prompt(bool allowAll, string how)
    {
        var time = new Stepped();
        adapter = new(new AcpClient(agent), @"C:\work", time: time) { AllowAll = allowAll, ConfigureWithin = TimeSpan.FromHours(1) };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        var values = how == "no-off" ? new[] { "on" } : ["off", "on"];
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("allow_all", allowAll ? "off" : "on", values))[1..]);
        if (how == "refused")
        {
            var id = (await Set("allow_all", allowAll ? "on" : "off")).GetProperty("id").GetInt64();
            agent.Say($$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32603,"message":"no"}""" + "}");
        }
        if (how == "timeout")
        {
            await Set("allow_all", "off");
            time.Advance(TimeSpan.FromHours(1));
        }
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => negotiate.WaitAsync(HangGuard));
        Assert.StartsWith("acp:permissions-", failed.Message, StringComparison.Ordinal);
        Assert.Null(adapter.SessionId);
        Assert.True(await agent.Silent());
    }

    // #9783 P1: an Ask launch is named only if its latest allow_all, read when the session is published, is off: a set answer that still says on,
    // a later set's answer that says on, or a config_option_update after the last answer that restores on, fails the launch, new or loaded.
    [Theory]
    [InlineData("answer")]
    [InlineData("load")]
    [InlineData("model")]
    [InlineData("update")]
    public async Task An_ask_launch_whose_allow_all_is_on_when_published_fails_before_any_prompt(string how)
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: how == "load" ? "sess_1" : null) { AllowAll = false, Options = how is "model" or "update" ? new(Model: "opus") : null };
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        var options = Configs(Option("model", "sonnet", "sonnet", "opus"), Option("allow_all", "on", "off", "on"));
        agent.Reply(await agent.Next(), how == "load" ? options : """{"sessionId":"sess_1",""" + options[1..]);
        var stillOn = how is "answer" or "load";
        agent.Reply(await Set("allow_all", "off"), Configs(Option("model", "sonnet", "sonnet", "opus"), Option("allow_all", stillOn ? "on" : "off", "off", "on")));
        if (how == "model") { agent.Reply(await Set("model", "opus"), Configs(Option("model", "opus", "sonnet", "opus"), Option("allow_all", "on", "off", "on"))); }
        if (how == "update")
        {
            var set = await Set("model", "opus");
            held.Open.Reset();
            agent.Reply(set, Configs(Option("model", "opus", "sonnet", "opus"), Option("allow_all", "off", "off", "on")));
            agent.Say(ConfigUpdate(Option("model", "opus", "sonnet", "opus") + "," + Option("allow_all", "on", "off", "on")));
            await Handled();
            held.Open.Set();
        }
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => negotiate.WaitAsync(HangGuard));
        Assert.StartsWith("acp:permissions-", failed.Message, StringComparison.Ordinal);
        Assert.Null(adapter.SessionId);
        Assert.True(await agent.Silent());
    }

    // #9783 P1 (Q25 m931): allow_all absent when the launch is configured but advertised on before the session is named, by a later set's answer
    // or a config_option_update after the last answer, fails an Ask launch too, new or loaded: the latest advertised value decides, not the first.
    [Theory]
    [InlineData(false, "answer")]
    [InlineData(false, "update")]
    [InlineData(true, "answer")]
    [InlineData(true, "update")]
    public async Task An_ask_launch_whose_allow_all_appears_on_after_being_absent_fails_before_any_prompt(bool load, string how)
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: load ? "sess_1" : null) { AllowAll = false, Options = new(Model: "opus") };
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        var options = Configs(Option("model", "sonnet", "sonnet", "opus"));
        agent.Reply(await agent.Next(), load ? options : """{"sessionId":"sess_1",""" + options[1..]);
        var set = await Set("model", "opus");
        held.Open.Reset();
        var answer = Option("model", "opus", "sonnet", "opus");
        agent.Reply(set, Configs(how == "answer" ? [answer, Option("allow_all", "on", "off", "on")] : [answer]));
        if (how == "update") { agent.Say(ConfigUpdate(answer + "," + Option("allow_all", "on", "off", "on"))); }
        await Handled();
        held.Open.Set();
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => negotiate.WaitAsync(HangGuard));
        Assert.StartsWith("acp:permissions-", failed.Message, StringComparison.Ordinal);
        Assert.Null(adapter.SessionId);
        Assert.True(await agent.Silent());
    }

    // #9783 CCR: allow_all absent when configured, advertised on, then withdrawn before the session is named: it was once on and nothing
    // says it is off now, so an Ask launch fails too, new or loaded. Only an allow_all never advertised keeps the spawn flag alone.
    [Theory]
    [InlineData(false, "answer")]
    [InlineData(false, "update")]
    [InlineData(true, "answer")]
    [InlineData(true, "update")]
    public async Task An_ask_launch_whose_allow_all_was_advertised_on_and_then_withdrawn_fails_before_any_prompt(bool load, string how)
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: load ? "sess_1" : null) { AllowAll = false, Options = new(Model: "opus") };
        var held = new HeldContext();
        var negotiate = HeldNegotiation(held);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        var options = Configs(Option("model", "sonnet", "sonnet", "opus"));
        agent.Reply(await agent.Next(), load ? options : """{"sessionId":"sess_1",""" + options[1..]);
        var set = await Set("model", "opus");
        held.Open.Reset();
        var answer = Option("model", "opus", "sonnet", "opus");
        agent.Reply(set, Configs(how == "answer" ? [answer, Option("allow_all", "on", "off", "on")] : [answer]));
        if (how == "update") { agent.Say(ConfigUpdate(answer + "," + Option("allow_all", "on", "off", "on"))); }
        agent.Say(ConfigUpdate(answer)); // withdrawn
        await Handled();
        held.Open.Set();
        var failed = await Assert.ThrowsAnyAsync<Exception>(() => negotiate.WaitAsync(HangGuard));
        Assert.StartsWith("acp:permissions-", failed.Message, StringComparison.Ordinal);
        Assert.Null(adapter.SessionId);
        Assert.True(await agent.Silent());
    }
    // A runtime that does not advertise allow_all keeps the spawn flag alone (AcpPermissions: an Ask spawn carries no allow flag, and one that
    // would is refused before it starts), so approvals stay as the spawn set them; that is logged, and the launch goes on (Eng m912).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_runtime_without_allow_all_keeps_the_spawn_flag_and_says_so(bool allowAll)
    {
        var logged = new List<string>();
        adapter = new(new AcpClient(agent), @"C:\work") { AllowAll = allowAll, Log = logged.Add };
        await Ready();
        Assert.Equal("sess_1", adapter.SessionId);
        // N7a's initialize fact comes first: Ready's runtime does not echo the read-only shell opt-in.
        Assert.Equal(["acp: the runtime did not confirm the read-only shell opt-in (approveReadOnlyShellCommands: absent)",
            $"allow_all={(allowAll ? "on" : "off")}: acp:config-not-offered"], logged);
    }

    // #9322: a mode the runtime does not offer is not run in another: the session is never named and the options after it are not sent.
    [Fact]
    public async Task A_new_session_whose_mode_is_not_offered_is_never_named()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { Options = new(Mode: "plan", Context: "long_context") };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("mode", Agent, Agent), Option("contextTier", "default", "default", "long_context"))[1..]);
        await negotiate.WaitAsync(HangGuard);
        Assert.Null(adapter.SessionId);
        Assert.Equal("mode=plan: acp:config-not-offered", adapter.ModeRefusal);
        Assert.True(await agent.Silent());
    }

    // #9322: a mode the runtime refuses fails a loaded session the same way.
    [Fact]
    public async Task A_loaded_session_whose_mode_is_refused_is_never_named()
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1") { Options = new(Mode: "plan") };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
        agent.Reply(await agent.Next(), Configs(Option("mode", Agent, Agent, Plan)));
        var id = (await Set("mode", Plan)).GetProperty("id").GetInt64();
        agent.Say($$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32603,"message":"no"}""" + "}");
        await negotiate.WaitAsync(HangGuard);
        Assert.Null(adapter.SessionId);
        Assert.Equal("mode=plan: acp:config-refused: code -32603", adapter.ModeRefusal);
        Assert.Null(adapter.ResumeFailure);
    }

    // #8308 review: a runtime turn and its permission request read while a set is in flight are neither dropped nor answered early: they are
    // reported once negotiation is done, in order, after "negotiated".
    [Fact]
    public async Task A_turn_and_a_request_read_while_configuring_are_reported_once_negotiated()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { Options = new(null, "high", null, null) };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("reasoning_effort", "medium", "medium", "high"))[1..]);
        var set = await Set("reasoning_effort", "high");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        AskPermission();
        await Handled(); // nothing answered the request while configuring
        agent.Reply(set, Configs(Option("reasoning_effort", "high", "medium", "high")));
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal<string>(["negotiated", "turn-start", "question"], await Events(3));
        Assert.True(await agent.Silent());
    }

    // #8308 review: past the hold cap a content update gives way, never a turn's start or idle, so the turn the runtime started while configuring
    // ends once negotiated rather than holding later prompts.
    [Fact]
    public async Task A_turn_read_while_configuring_past_the_hold_cap_keeps_its_idle_over_its_content()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 2) { Options = new(null, "high", null, null) };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("reasoning_effort", "medium", "medium", "high"))[1..]);
        var set = await Set("reasoning_effort", "high");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        agent.Update("agent_message_chunk");
        agent.Update("agent_message_chunk");
        Runtime("assistant.idle");
        await Handled();
        agent.Reply(set, Configs(Option("reasoning_effort", "high", "medium", "high")));
        await negotiate.WaitAsync(HangGuard);
        Assert.Null(adapter.Running); // the held turn ended, so later prompts are not left waiting behind it
    }

    // #8308 review: a request read while configuring past what may be held is answered "cancelled" there and then, never left unanswered.
    [Fact]
    public async Task A_request_read_while_configuring_past_the_hold_cap_is_cancelled_not_left_unanswered()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 1) { Options = new(null, "high", null, null) };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("reasoning_effort", "medium", "medium", "high"))[1..]);
        var set = await Set("reasoning_effort", "high");
        AskPermission("7");
        AskPermission("8");
        var refused = await agent.Next();
        Assert.Equal((8, "cancelled"), (refused.GetProperty("id").GetInt32(), refused.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        agent.Reply(set, Configs(Option("reasoning_effort", "high", "medium", "high")));
        await negotiate.WaitAsync(HangGuard);
    }

    // A set the runtime never answers is refused as a timeout once its own bound passes; negotiation goes on to the next option, and the
    // abandoned request's late answer is dropped. The bound runs on a stepped clock, moved only past the unanswered set (never wall time).
    [Fact]
    public async Task A_set_the_runtime_never_answers_is_refused_as_a_timeout_and_the_next_option_is_still_sent()
    {
        var time = new Stepped();
        adapter = new(new AcpClient(agent), @"C:\work", time: time) { Options = new("opus", "high"), ConfigureWithin = TimeSpan.FromHours(1) };
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1",""" + Configs(Option("model", "sonnet", "sonnet", "opus"), Option("reasoning_effort", "medium", "medium", "high"))[1..]);
        var unanswered = await Set("model", "opus");
        time.Advance(TimeSpan.FromHours(1));
        agent.Reply(await Set("reasoning_effort", "high"), Configs(Option("reasoning_effort", "high", "medium", "high")));
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal("sess_1", adapter.SessionId);
        Assert.Equal(["model=opus: acp:config-timeout: no answer within 3600 s"], adapter.ConfigRefusals);
        agent.Reply(unanswered, Configs(Option("model", "opus", "sonnet", "opus")));
        Assert.True(await agent.Silent());
        Assert.Equal("high", adapter.Config!.Value[0].GetProperty("currentValue").GetString());
    }

    // F25 #7807: a runtime that never answers initialize fails a bounded negotiation with a timeout, rather than leaving the keeper unnamed.
    [Fact]
    public async Task A_bounded_negotiation_the_agent_never_answers_fails_with_a_timeout()
    {
        adapter = new(new AcpClient(agent), @"C:\work") { NegotiateWithin = TimeSpan.FromMilliseconds(100) };
        var negotiate = adapter.NegotiateAsync(default);
        Assert.Equal("initialize", (await agent.Next()).GetProperty("method").GetString());
        var failed = await Assert.ThrowsAsync<TimeoutException>(() => negotiate.WaitAsync(HangGuard));
        Assert.StartsWith("acp:negotiation-timeout", failed.Message, StringComparison.Ordinal);
        Assert.Null(adapter.SessionId);
    }

    // A keeper spawned again after an app update loads its session (session/load) rather than starting one. The history the load replays
    // is never a turn's content; prompts then go to the loaded session. An agent without loadSession, or a load that fails, leaves no session.
    [Theory]
    [InlineData("loaded")]
    [InlineData("unsupported")]
    [InlineData("failed")]
    public async Task A_resumed_session_is_loaded_and_a_load_that_cannot_happen_leaves_no_session(string how)
    {
        adapter = new(new AcpClient(agent), @"C:\work", resume: "sess_1");
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":""" + (how == "unsupported" ? "{}" : """{"loadSession":true}""") + "}");
        if (how != "unsupported")
        {
            var (load, p) = await agent.Next() is var l ? (l, l.GetProperty("params")) : default;
            Assert.Equal(("session/load", "sess_1", @"C:\work", 0), (load.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
                p.GetProperty("cwd").GetString(), p.GetProperty("mcpServers").GetArrayLength()));
            agent.Update("agent_message_chunk");
            Commands("""{"name":"compact"}"""); // the load replays the session's commands before it answers
            var id = load.GetProperty("id").GetInt64();
            agent.Say(how == "loaded" ? $$"""{"jsonrpc":"2.0","id":{{id}},"result":null}""" : $$"""{"jsonrpc":"2.0","id":{{id}},"error":{"code":-32002,"message":"not found"}""" + "}");
        }
        await negotiate;
        Assert.Equal(how == "loaded" ? "sess_1" : null, adapter.SessionId);
        Assert.Equal<string>(how == "loaded" ? ["compact"] : [], adapter.Commands);
        Assert.Equal(how switch { "loaded" => null, "unsupported" => "acp:load-unsupported", _ => "acp:load-failed:" },
            adapter.ResumeFailure?[..Math.Min(adapter.ResumeFailure.Length, how == "failed" ? 16 : 99)]);
        if (how != "loaded") { Assert.True(await agent.Silent()); return; }
        var sent = adapter.SendAsync(Env("hello"), default);
        await Prompted("hello");
        Assert.False(sent.IsCompleted && (await sent).Outcome != Outcome.Admitted);
    }

    async Task<JsonElement> Prompted(string text)
    {
        var (prompt, p) = await agent.Next() is var m ? (m, m.GetProperty("params")) : default;
        Assert.Equal(("session/prompt", "sess_1", "text", text), (prompt.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
            p.GetProperty("prompt")[0].GetProperty("type").GetString(), p.GetProperty("prompt")[0].GetProperty("text").GetString()));
        return prompt;
    }
    // Background work (#8288 row 9) is read through its own helper below, so the event lists here leave it out.
    Task<List<string>> Events(int count) => adapter.SubscribeAsync(0, default).Select(e => e.Kind).Where(k => k != "background").Take(count).ToListAsync().AsTask().WaitAsync(HangGuard);

    // A reply's attachments (InboxPrompt): its words, then each staged file, an image inline only when the agent declared it takes images,
    // anything else (or with images off) a resource_link to the staged copy. A body that is not a prompt is refused without effect.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_prompt_with_attachments_sends_its_words_then_each_file_inline_or_as_a_link(bool images)
    {
        var dir = Directory.CreateTempSubdirectory("acp-attach-").FullName;
        try
        {
            var png = Path.Combine(dir, "a-shot.png");
            var pdf = Path.Combine(dir, "b-doc.pdf");
            File.WriteAllBytes(png, [0x89, 0x50, 0x4E, 0x47, 1, 2]);
            File.WriteAllBytes(pdf, "%PDF-1"u8.ToArray());
            await Ready(images ? """{"loadSession":true,"promptCapabilities":{"image":true}}""" : """{"loadSession":true}""");
            Assert.Equal(images, adapter.TakesImages);
            var bad = Encoding.UTF8.GetBytes("""{"text":"x","files":[{"path":"relative.png","name":"r","mimeType":"image/png","size":1}]}""");
            Assert.Equal((Outcome.Unsupported, "unsupported:prompt-body"), await adapter.SendAsync(Prompt(bad), default) is var r ? (r.Outcome, r.Reason) : default);

            var body = InboxPrompt.Encode("see these", [new(png, "shot.png", "image/png", 6), new(pdf, "doc.pdf", "application/pdf", 6)]);
            _ = adapter.SendAsync(Prompt(body), default);
            var blocks = (await agent.Next()).GetProperty("params").GetProperty("prompt");
            Assert.Equal(3, blocks.GetArrayLength());
            Assert.Equal(("text", "see these"), (blocks[0].GetProperty("type").GetString(), blocks[0].GetProperty("text").GetString()));
            if (images)
            {
                Assert.Equal(("image", "image/png", Convert.ToBase64String(File.ReadAllBytes(png)), new Uri(png).AbsoluteUri), (blocks[1].GetProperty("type").GetString(),
                    blocks[1].GetProperty("mimeType").GetString(), blocks[1].GetProperty("data").GetString(), blocks[1].GetProperty("uri").GetString()));
            }
            else
            {
                Assert.Equal(("resource_link", "shot.png", new Uri(png).AbsoluteUri, 6), (blocks[1].GetProperty("type").GetString(),
                    blocks[1].GetProperty("name").GetString(), blocks[1].GetProperty("uri").GetString(), blocks[1].GetProperty("size").GetInt32()));
            }
            Assert.Equal(("resource_link", "doc.pdf", "application/pdf", new Uri(pdf).AbsoluteUri), (blocks[2].GetProperty("type").GetString(),
                blocks[2].GetProperty("name").GetString(), blocks[2].GetProperty("mimeType").GetString(), blocks[2].GetProperty("uri").GetString()));
            Assert.False(blocks[2].TryGetProperty("data", out _));
        }
        finally { Directory.Delete(dir, true); }

        static Envelope Prompt(byte[] bytes) => Envelope.Create(new(1, Guid.NewGuid(), "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1,
            Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, InboxPrompt.ContentType, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)),
            bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    [Fact]
    public async Task Negotiation_initializes_creates_a_session_and_declares_steer_unsupported()
    {
        Assert.Null(adapter.SessionId);
        var n = await Ready();
        Assert.Equal("sess_1", adapter.SessionId);
        var caps = n.Capabilities.Declared;
        Assert.Equal((Support.Unsupported, "acp:one-prompt-per-turn"), (caps[Cap.Steer].Level, caps[Cap.Steer].Reason));
        Assert.Equal((Support.Qualified, "session", "cancel-unknown-only"), (caps[Cap.CancelScope].Level, caps[Cap.CancelScope].Reason, caps[Cap.CancelTurn].Reason));
        // Questions, answers and their resolution (the tool call progressing after the response) are qualified.
        Assert.Equal((Support.Qualified, Support.Qualified, Support.Qualified, "acp:tool-call-update-after-response"), (caps[Cap.Questions].Level,
            caps[Cap.Answer].Level, caps[Cap.AnswerResolution].Level, caps[Cap.AnswerResolution].Reason));
        Assert.Equal((true, false), (n.Capabilities.Allows(Cap.Append) && n.Capabilities.Allows(Cap.NextTurn),
            n.Capabilities.Allows(Cap.NextEligibleBoundary) || n.Capabilities.Allows(Cap.EffectTimeFencing)));
        Assert.Equal((256 * 1024, (string?)null, adapter.RuntimeEpoch), (n.Capabilities.MaxInputBytes, n.Snapshot.TurnId, n.RuntimeEpoch));
        Assert.Equal((Outcome.Unsupported, true), await adapter.SteerAsync(Env("now"), default) is var s ? (s.Outcome, s.ProvenNoEffect) : default);
        var big = await adapter.SendAsync(Env("", pad: 256 * 1024 + 1), default);
        Assert.Equal((Outcome.Unsupported, true, "unsupported:max-input-bytes"), (big.Outcome, big.ProvenNoEffect, big.Reason));
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Send_while_idle_prompts_once_per_operation_and_tracks_admission_ingestion_and_turn_end()
    {
        await Ready();
        agent.DuringPrompt = "agent_message_chunk";
        var env = Env("hello");
        var admitted = await adapter.SendAsync(env, default).WaitAsync(HangGuard);
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), (admitted.Outcome, admitted.State));
        Assert.Equal(admitted, await adapter.SendAsync(env, default));
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), await adapter.SendAsync(Env("other", env.Fields.OperationId), default) is var c ? (c.Outcome, c.ProvenNoEffect, c.State) : default);
        var prompt = await Prompted("hello");
        Assert.Equal(admitted.NativeId, (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn"], await Events(4));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        Assert.Equal(Outcome.AlreadyCompleted, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, default)).Outcome);
        Assert.True(await agent.Silent());
    }
    [Fact]
    public async Task Sends_while_a_turn_runs_are_held_never_refused_or_typed_then_submitted_urgent_first_then_in_fifo_order()
    {
        await Ready();
        agent.Update("available_commands_update");
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        agent.Update("available_commands_update");
        agent.Update("current_mode_update");
        var (second, third) = (adapter.SendAsync(Env("second"), default), adapter.SendAsync(Env("third", cls: MessageClass.Urgent), default));
        Assert.True(await agent.Silent() && !second.IsCompleted && !third.IsCompleted);
        // The keeper's watch sees the turn holding them (KeeperWatch).
        Assert.Equal(("acp-turn-1", 2), adapter.Running is { } r1 ? (r1.Turn, r1.Held) : default);
        // And the keeper's report to its host counts the urgent one (KeeperTurnReport).
        Assert.Equal(("acp-turn-1", 2, 1), adapter.TurnReport is { } t1 ? (t1.Turn, t1.Held, t1.Urgent) : default);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        // Urgent mail goes ahead of normal mail held before it (#8088 GlsQn).
        var next = await Prompted("third");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await third.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
        Assert.Equal(("acp-turn-2", 1), adapter.Running is { } r2 ? (r2.Turn, r2.Held) : default);
        Assert.Equal(0, adapter.TurnReport?.Urgent);
        Assert.True(await agent.Silent() && !second.IsCompleted);
        agent.Reply(next, """{"stopReason":"max_tokens"}""");
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await second.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn", "turn-start", "turn-end:max_tokens", "turn-start"], await Events(6));
    }
    static Envelope Urgent(string text, OriginKind from = OriginKind.Agent) => Env(text) is var e
        ? Envelope.Create(e.Fields with { Class = MessageClass.Urgent }, new(from, "pc", from == OriginKind.Agent ? "peer" : null)) : null!;
    const string Steering = """{"steering":{"supported":true}}""";
    // Urgent mail during a turn goes into it with _session/steering when the agent advertises steering: provider-admitted on that turn, never
    // cancelling it and never claimed ingested. promptRequired (the turn just ended) or an error answer sends it the usual way, as the next prompt.
    [Theory]
    [InlineData("injected")]
    [InlineData("promptRequired")]
    [InlineData("error")]
    public async Task Urgent_mail_during_a_turn_is_steered_into_it_and_otherwise_becomes_the_next_prompt(string answer)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var urgent = Urgent("now");
        var sent = adapter.SendAsync(urgent, default);
        var (steer, p) = await agent.Next() is var m ? (m, m.GetProperty("params")) : default;
        Assert.Equal(("_session/steering", "sess_1", "now", "promptRequired"), (steer.GetProperty("method").GetString(), p.GetProperty("sessionId").GetString(),
            p.GetProperty("prompt")[0].GetProperty("text").GetString(), p.GetProperty("_meta").GetProperty("steering").GetProperty("idleBehavior").GetString()));
        if (answer == "error") { agent.Say("""{"jsonrpc":"2.0","id":ID,"error":{"code":-32601,"message":"no"}}""".Replace("ID", steer.GetProperty("id").GetInt64().ToString())); }
        else { agent.Reply(steer, $$"""{"outcome":"{{answer}}"}"""); }
        if (answer == "injected")
        {
            Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await sent.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
            Assert.Equal(r.NativeId, (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
            agent.Reply(first, """{"stopReason":"end_turn"}""");
            Assert.Equal<string>(["negotiated", "turn-start", "steered", "turn-end:end_turn"], await Events(4));
            Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default)).State);
            Assert.True(await agent.Silent());
            await adapter.SendAsync(Env("second"), default);
            var second = await Prompted("second");
            var again = adapter.SendAsync(Urgent("again"), default); // within a minute of the last steer: waits for the next prompt
            Assert.True(await agent.Silent() && !again.IsCompleted);
            var owner = adapter.SendAsync(Urgent("owner", OriginKind.Person), default); // the owner's mail is never limited
            var steered = await agent.Next();
            Assert.Equal(("_session/steering", "owner"), (steered.GetProperty("method").GetString(),
                steered.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()));
            agent.Reply(steered, """{"outcome":"injected"}""");
            Assert.Equal(Outcome.Admitted, (await owner.WaitAsync(HangGuard)).Outcome);
            Assert.True(await agent.Silent() && !again.IsCompleted);
            agent.Reply(second, """{"stopReason":"end_turn"}""");
            await Prompted("again");
            return;
        }
        Assert.True(await agent.Silent() && !sent.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("now");
        Assert.Equal(Outcome.Admitted, (await sent.WaitAsync(HangGuard)).Outcome);
    }
    // Without the agent's steering advertisement, or with no turn running, urgent mail is a prompt like any other.
    [Fact]
    public async Task Urgent_mail_is_never_steered_unless_advertised_and_a_turn_runs()
    {
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var held = adapter.SendAsync(Urgent("held"), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        agent.Reply(await Prompted("held"), """{"stopReason":"end_turn"}""");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal(Outcome.Admitted, (await adapter.SendAsync(Urgent("idle"), default).WaitAsync(HangGuard)).Outcome);
        await Prompted("idle");
    }
    sealed class Ticks : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref Now);
        public void Add(TimeSpan by) => Interlocked.Add(ref Now, by.Ticks);
    }
    sealed class Stepped : TimeProvider
    {
        readonly List<Armed> timers = []; long now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() { lock (timers) { return now; } }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) { var t = new Armed(this, () => callback(state)); t.Change(dueTime, period); return t; }
        public void Advance(TimeSpan by)
        {
            Armed[] due;
            lock (timers) { now += by.Ticks; due = [.. timers.Where(t => t.Due <= now)]; timers.RemoveAll(due.Contains); }
            foreach (var t in due) { t.Fire(); }
        }
        sealed class Armed(Stepped clock, Action fire) : ITimer
        {
            public long Due;
            public void Fire() => fire();
            public bool Change(TimeSpan dueTime, TimeSpan period) { lock (clock.timers) { clock.timers.Remove(this); if (dueTime != Timeout.InfiniteTimeSpan) { Due = clock.now + dueTime.Ticks; clock.timers.Add(this); } } return true; }
            public void Dispose() { lock (clock.timers) { clock.timers.Remove(this); } }
            public ValueTask DisposeAsync() { Dispose(); return default; }
        }
    }
    async Task<JsonElement> Steered(string text, string answer = "injected")
    {
        var steer = await agent.Next();
        Assert.Equal(("_session/steering", text), (steer.GetProperty("method").GetString(), steer.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString()));
        agent.Reply(steer, $$"""{"outcome":"{{answer}}"}""");
        return steer;
    }
    // Nothing waits on a turn held open by background agents: an agent's urgent mail limited inside the minute is steered once the minute is
    // up, and normal mail once held HoldBound, each at most one a minute. A steer not injected is never tried again: it goes as the next prompt.
    [Fact]
    public async Task Held_mail_is_steered_into_a_running_turn_when_due_at_most_one_a_minute()
    {
        var time = new Ticks();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: time);
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var a = adapter.SendAsync(Urgent("a"), default);
        await Steered("a");
        Assert.Equal(Outcome.Admitted, (await a.WaitAsync(HangGuard)).Outcome);
        var b = adapter.SendAsync(Urgent("b"), default);
        var minute = await clock.Pending(CopilotAcpAdapter.SteerEvery);
        Assert.True(await agent.Silent() && !b.IsCompleted);
        time.Add(CopilotAcpAdapter.SteerEvery);
        minute.SetResult();
        await Steered("b");
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), await b.WaitAsync(HangGuard) is var r ? (r.Outcome, r.State) : default);
        var c = adapter.SendAsync(Env("c"), default);
        var bound = await clock.Pending(CopilotAcpAdapter.HoldBound);
        Assert.True(await agent.Silent() && !c.IsCompleted);
        time.Add(CopilotAcpAdapter.HoldBound);
        _ = adapter.SendAsync(Env("d"), default); // held after c: c's failed steer keeps c ahead of it (#8134 GrDJr)
        bound.SetResult();
        await Steered("c", "promptRequired");
        Assert.True(await agent.Silent() && !c.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("c");
        Assert.Equal(Outcome.Admitted, (await c.WaitAsync(HangGuard)).Outcome);
    }
    // A turn the runtime started itself is a steering target too: held mail never waits on its idle, even once held HoldBound.
    [Fact]
    public async Task Held_mail_is_steered_into_a_turn_the_runtime_started()
    {
        var time = new Ticks();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: time);
        await Ready(meta: Steering);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard);
        _ = adapter.SendAsync(Urgent("/compact", OriginKind.Person), default); // a slash command is never steered: it waits for idle (#8134 GquGM)
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        await Steered("now");
        Assert.Equal((Outcome.Admitted, "acp-run-1"), await urgent.WaitAsync(HangGuard) is var u ? (u.Outcome, u.NativeId) : default);
        var c = adapter.SendAsync(Env("c"), default);
        var bound = await clock.Pending(CopilotAcpAdapter.HoldBound);
        Assert.True(await agent.Silent() && !c.IsCompleted);
        time.Add(CopilotAcpAdapter.HoldBound);
        bound.SetResult();
        await Steered("c");
        Assert.Equal((Outcome.Admitted, "acp-run-1"), await c.WaitAsync(HangGuard) is var r ? (r.Outcome, r.NativeId) : default);
        Runtime("assistant.idle");
        agent.Reply(await Prompted("/compact"), """{"stopReason":"end_turn"}""");
        await adapter.SendAsync(Env("next"), default);
        await Prompted("next");
    }
    // Q12 on #8134: a runtime turn that ends and is succeeded before the steer is written is never steered (the mail goes as the next prompt);
    // one succeeded after it is written leaves the steer unknown, never credited to the old turn.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)] // #8134 GquGS: answered as the transport closes, never settled by that close
    public async Task A_steer_is_never_credited_to_a_runtime_turn_that_was_succeeded(bool? beforeWrite)
    {
        // Closed as the steer's answer is taken, before the adapter acts on it (cancelling its answer bound runs this inline).
        if (beforeWrite is null) { adapter = new(new AcpClient(agent), @"C:\work", wait: (d, ct) => { if (d == CopilotAcpAdapter.SteerAnswerWithin) { ct.Register(() => { agent.Close(); SpinWait.SpinUntil(() => adapter.Running is null, HangGuard); }); } return Task.Delay(d, ct); }); }
        await Ready(meta: Steering);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard);
        void Succeed() { Runtime("assistant.idle"); Runtime("assistant.turn_start", """{"turnId":"1"}"""); Assert.True(SpinWait.SpinUntil(() => adapter.Running?.Turn == "acp-run-2", HangGuard)); }
        // The mark runs off the caller's thread: the run is succeeded only once it is seen, never assumed from a quiet wire.
        var marked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (beforeWrite == true) { adapter.BeforeWrite = _ => { adapter.BeforeWrite = null; Succeed(); marked.SetResult(); return true; }; }
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        if (beforeWrite == true)
        {
            await marked.Task.WaitAsync(HangGuard);
            Assert.True(await agent.Silent());
            Runtime("assistant.idle");
            agent.Reply(await Prompted("now"), """{"stopReason":"end_turn"}""");
            Assert.Equal((Outcome.Admitted, "acp-turn-1"), await urgent.WaitAsync(HangGuard) is var p ? (p.Outcome, p.NativeId) : default);
            return;
        }
        var steer = await agent.Next();
        if (beforeWrite == false) { Succeed(); }
        agent.Reply(steer, """{"outcome":"injected"}""");
        Assert.Equal(Outcome.Unknown, (await urgent.WaitAsync(HangGuard)).Outcome);
    }
    // Quiesce pauses steering as it pauses prompts: mail due while quiesced keeps custody and is steered once resumed.
    [Fact]
    public async Task Nothing_is_steered_while_quiesced_and_held_mail_goes_on_resume()
    {
        var time = new Ticks();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: time);
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var c = adapter.SendAsync(Env("c"), default);
        var bound = await clock.Pending(CopilotAcpAdapter.HoldBound);
        await adapter.QuiesceAsync(default);
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        time.Add(CopilotAcpAdapter.HoldBound);
        bound.SetResult();
        Assert.True(await agent.Silent() && !c.IsCompleted && !urgent.IsCompleted);
        await adapter.ResumeAsync(adapter.RuntimeEpoch, default);
        await Steered("now");
        await Steered("c");
        Assert.Equal(Outcome.Admitted, (await c.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
    }
    // One steer is out at a time, so the first chosen (urgent before held) is the first written: a second waits for the first's answer.
    [Fact]
    public async Task A_second_steer_waits_for_the_first_steers_answer()
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var a = adapter.SendAsync(Urgent("a", OriginKind.Person), default);
        var steer = await agent.Next();
        Assert.Equal("a", steer.GetProperty("params").GetProperty("prompt")[0].GetProperty("text").GetString());
        var b = adapter.SendAsync(Urgent("b", OriginKind.Person), default);
        Assert.True(await agent.Silent() && !b.IsCompleted);
        agent.Reply(steer, """{"outcome":"injected"}""");
        Assert.Equal(Outcome.Admitted, (await a.WaitAsync(HangGuard)).Outcome);
        await Steered("b");
        Assert.Equal(Outcome.Admitted, (await b.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
    }
    // Q16 #8134 P1: a steer never answered holds the one-steer guard only SteerAnswerWithin. It is then left reconciling, never sent again, and
    // later urgent and held mail goes on; its late answer changes nothing.
    [Fact]
    public async Task A_steer_never_answered_releases_the_guard_after_its_bound_and_is_never_sent_again()
    {
        Clocked();
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var a = Urgent("a", OriginKind.Person);
        var sentA = adapter.SendAsync(a, default);
        var lostSteer = await agent.Next();
        var b = adapter.SendAsync(Urgent("b", OriginKind.Person), default);
        var held = adapter.SendAsync(Env("held"), default);
        Assert.True(await agent.Silent() && !sentA.IsCompleted && !b.IsCompleted);
        // The turn's silence check (SilentCheck, armed at the prompt's write) waits as long, so the steer's bound is the latest such wait.
        Assert.Equal(TurnSettle.SilentCheck, CopilotAcpAdapter.SteerAnswerWithin);
        (await clock.Pending(CopilotAcpAdapter.SteerAnswerWithin, latest: true)).SetResult();
        Assert.Equal((Outcome.Unknown, "outcome-unknown:steer-unanswered"), await sentA.WaitAsync(HangGuard) is var r ? (r.Outcome, r.Reason) : default);
        await Steered("b");
        Assert.Equal(Outcome.Admitted, (await b.WaitAsync(HangGuard)).Outcome);
        agent.Reply(lostSteer, """{"outcome":"promptRequired"}""");
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("held");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.True(await agent.Silent());
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(a.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
    }
    // R10 P1: a turn whose prompt response was unreadable is lost (it stays current, never ended), so nothing is steered into it: no urgent
    // mail, and no steer timer re-arming for held mail against a target that will never settle it.
    [Fact]
    public async Task Nothing_is_steered_into_a_lost_turn()
    {
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait, time: new Ticks());
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        agent.Reply(await Prompted("first"), """{"unexpected":true}""");
        Assert.Equal<string>(["negotiated", "turn-start", "unknown"], await Events(3));
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        var normal = adapter.SendAsync(Env("later"), default);
        Assert.True(await agent.Silent() && !urgent.IsCompleted && !normal.IsCompleted);
        await Assert.ThrowsAsync<TimeoutException>(() => clock.Pending(CopilotAcpAdapter.HoldBound).WaitAsync(TimeSpan.FromMilliseconds(200)));
    }
    // R10 P3: mail cancelled while its steer is being answered is withdrawn when the steer is not taken, never sent later as a prompt.
    [Theory]
    [InlineData("promptRequired")]
    [InlineData("error")]
    public async Task A_steer_not_taken_after_its_mail_was_cancelled_is_withdrawn_never_prompted(string answer)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        using var cts = new CancellationTokenSource();
        var sent = adapter.SendAsync(Urgent("now"), cts.Token);
        var steer = await agent.Next();
        Assert.Equal("_session/steering", steer.GetProperty("method").GetString());
        cts.Cancel();
        if (answer == "error") { agent.Say("""{"jsonrpc":"2.0","id":ID,"error":{"code":-32601,"message":"no"}}""".Replace("ID", steer.GetProperty("id").GetInt64().ToString())); }
        else { agent.Reply(steer, """{"outcome":"promptRequired"}"""); }
        Assert.Equal((Outcome.Refused, "withdrawn-before-prompt", true), await sent.WaitAsync(HangGuard) is var r ? (r.Outcome, r.Reason, r.ProvenNoEffect) : default);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        Assert.True(await agent.Silent());
        // Not cancelled, a steer not taken goes back to the FIFO with its withdrawal armed again: a cancel then still withdraws it.
        await adapter.SendAsync(Env("second"), default);
        var second = await Prompted("second");
        using var later = new CancellationTokenSource();
        var again = adapter.SendAsync(Urgent("again", OriginKind.Person), later.Token);
        agent.Reply(await agent.Next(), """{"outcome":"promptRequired"}""");
        Assert.True(await agent.Silent() && !again.IsCompleted);
        later.Cancel();
        Assert.Equal((Outcome.Refused, "withdrawn-before-prompt"), await again.WaitAsync(HangGuard) is var w ? (w.Outcome, w.Reason) : default);
        agent.Reply(second, """{"stopReason":"end_turn"}""");
        Assert.True(await agent.Silent());
    }
    // Q2 #8088 P1: a steer is a write like a prompt. The keeper's mark (single-shot, as the journal's is) is asked before its first byte; a steer
    // it will not mark is refused unsent, and one that falls back to a prompt (promptRequired) was marked already, so it is not asked again.
    [Fact]
    public async Task A_steer_is_written_only_after_its_mark_and_its_prompt_fallback_keeps_that_mark()
    {
        await Ready(meta: Steering);
        var (refused, marks) = (Urgent("refused", OriginKind.Person), new Dictionary<Guid, int>());
        adapter.BeforeWrite = id => { lock (marks) { marks[id] = marks.GetValueOrDefault(id) + 1; return marks[id] == 1 && id != refused.Fields.OperationId; } };
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        Assert.Equal(new AdapterResult(Outcome.Refused, Reason: "acp:unmarked-before-write", ProvenNoEffect: true),
            await adapter.SendAsync(refused, default).WaitAsync(HangGuard));
        Assert.True(await agent.Silent());
        var now = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(now, default);
        var steer = await agent.Next();
        Assert.Equal("_session/steering", steer.GetProperty("method").GetString());
        agent.Reply(steer, """{"outcome":"promptRequired"}""");
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("now");
        Assert.Equal(Outcome.Admitted, (await sent.WaitAsync(HangGuard)).Outcome);
        Assert.Equal(1, marks[now.Fields.OperationId]);
    }
    // Q2 #8088 P1: only promptRequired or a JSON-RPC error proves a steer was not taken. Any other answer may have injected it, so it stays
    // reconciling and is never sent again as a prompt.
    [Theory]
    [InlineData("""{"result":{"outcome":"queued"}}""")]
    [InlineData("""{"result":{}}""")]
    [InlineData("""{"result":{"outcome":7}}""")]
    [InlineData("""{"result":{"outcome":"injected"},"error":{"code":-32601,"message":"no"}}""")] // #8088 Gq9iZ: both is malformed, not an error
    public async Task An_unrecognised_steer_answer_leaves_it_reconciling_and_never_sends_it_again(string answer)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var urgent = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(urgent, default);
        agent.Say($$"""{"jsonrpc":"2.0","id":{{(await agent.Next()).GetProperty("id").GetInt64()}},{{answer[1..^1]}}}""");
        Assert.Equal(Outcome.Unknown, (await sent.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        Assert.True(await agent.Silent());
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
    }
    // #8088 GlsQn/GqoiO: urgent mail not steered (no steering, or a steer the agent declined) is held ahead of normal mail, and no prompt starts
    // while a steer is out, so a steer meant for a turn that just ended is never injected into the next one.
    [Theory]
    [InlineData("{}")]
    [InlineData(Steering)]
    public async Task Urgent_mail_not_steered_goes_before_held_mail_and_no_prompt_starts_while_a_steer_is_out(string meta)
    {
        await Ready(meta: meta);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var normal = adapter.SendAsync(Env("normal"), default);
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        var steer = meta == Steering ? await agent.Next() : default;
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        if (meta == Steering)
        {
            Assert.True(await agent.Silent() && !normal.IsCompleted);
            agent.Reply(steer, """{"outcome":"promptRequired"}""");
        }
        agent.Reply(await Prompted("now"), """{"stopReason":"end_turn"}""");
        await Prompted("normal");
        Assert.Equal(Outcome.Admitted, (await urgent.WaitAsync(HangGuard)).Outcome);
    }
    // Q2 #8088 P1: a steered message is settled when its turn ends: still provider-admitted (never claimed ingested), and reported settled.
    // #10374 (Eng R8): steer-settled (delivered) only when that turn ran on to its own end; one cancelled, failed or already over when the
    // steer was taken is steer-unconfirmed, so its sender sends it again.
    [Theory]
    [InlineData("end_turn", Receipt.SteerSettled)]
    [InlineData("cancelled", Receipt.SteerUnconfirmed)]
    [InlineData("error", Receipt.SteerUnconfirmed)]
    [InlineData("over", Receipt.SteerUnconfirmed)]
    public async Task A_steered_message_is_settled_by_how_its_turn_ended(string end, string reason)
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var urgent = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(urgent, default);
        var steer = await agent.Next();
        if (end == "over") { agent.Reply(first, """{"stopReason":"end_turn"}"""); await Events(3); }
        agent.Reply(steer, """{"outcome":"injected"}""");
        await sent.WaitAsync(HangGuard);
        if (end != "over") { Assert.Null((await adapter.QueryOutcomeAsync(urgent.Fields.OperationId, default)).Reason); }
        if (end == "error") { Fail(first); } else if (end != "over") { agent.Reply(first, $$"""{"stopReason":"{{end}}"}"""); }
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted, reason), await Settled(urgent.Fields.OperationId));
    }
    // #10374 (Eng R8): steered into a runtime turn, it is steer-settled when that turn idles and steer-unconfirmed when its idle says aborted.
    [Theory]
    [InlineData("{}", Receipt.SteerSettled)]
    [InlineData("""{"aborted":true}""", Receipt.SteerUnconfirmed)]
    public async Task A_message_steered_into_a_runtime_turn_is_settled_by_how_its_idle_ended(string idle, string reason)
    {
        await Ready(meta: Steering);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Assert.Equal<string>(["negotiated", "turn-start"], await Events(2));
        var urgent = Urgent("now", OriginKind.Person);
        var sent = adapter.SendAsync(urgent, default);
        agent.Reply(await agent.Next(), """{"outcome":"injected"}""");
        await sent.WaitAsync(HangGuard);
        Runtime("assistant.idle", idle);
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted, reason), await Settled(urgent.Fields.OperationId));
    }
    async Task<(Outcome, S?, string?)> Settled(Guid op)
    {
        AdapterResult q = default!;
        Assert.True(SpinWait.SpinUntil(() => (q = adapter.QueryOutcomeAsync(op, default).Result).Reason is not null, HangGuard));
        return (q.Outcome, q.State, q.Reason);
    }
    // #7800: one line on the runtime's stdout that was not a message ended the reader, and every later prompt read as transport-closed.
    [Theory]
    [InlineData("copilot 1.0.125 starting"), InlineData(""), InlineData("[1,2]"), InlineData("{\"jsonrpc\":")]
    public async Task A_line_that_is_not_a_message_is_passed_over_and_the_session_goes_on_taking_prompts(string noise)
    {
        await Ready();
        agent.Say(noise);
        var sent = await adapter.SendAsync(Env("after"), default).WaitAsync(HangGuard);
        Assert.Equal((Outcome.Admitted, S.ProviderAdmitted), (sent.Outcome, sent.State));
        var prompt = await Prompted("after");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
    }
    [Fact]
    public async Task Malformed_prompt_response_blocks_dispatch_then_transport_close_stays_reconciling_and_unknown()
    {
        await Ready();
        var env = Env("working");
        await adapter.SendAsync(env, default);
        var prompt = await Prompted("working");
        var held = adapter.SendAsync(Env("held"), default);
        agent.Reply(prompt, "{}");
        Assert.Equal<string>(["negotiated", "turn-start", "unknown"], await Events(3));
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Close();
        Assert.Equal((Outcome.Refused, true, "acp:transport-closed"), await held.WaitAsync(HangGuard) is var h ? (h.Outcome, h.ProvenNoEffect, h.Reason) : default);
        Assert.Equal((Outcome.Unknown, S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
    }
    // #8397: the keeper's mark is asked before a prompt's first byte, never after. A prompt it will not mark is not written and is refused as
    // never sent (the keeper journals it not-submitted), and the session takes its next prompt.
    [Fact]
    public async Task A_prompt_is_written_only_after_its_mark_and_an_unmarked_one_is_refused_unsent()
    {
        await Ready();
        var order = new List<string>();
        adapter.BeforeWrite = _ => { order.Add("mark"); return true; };
        agent.OnPrompt = () => order.Add("write");
        await adapter.SendAsync(Env("one"), default);
        var prompt = await Prompted("one");
        Assert.Equal<string>(["mark", "write"], order);
        adapter.BeforeWrite = _ => false;
        var held = adapter.SendAsync(Env("two"), default);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal(new AdapterResult(Outcome.Refused, Reason: "acp:unmarked-before-write", ProvenNoEffect: true), await held.WaitAsync(HangGuard));
        Assert.True(await agent.Silent());
        adapter.BeforeWrite = null;
        _ = adapter.SendAsync(Env("three"), default);
        await Prompted("three");
    }
    [Fact]
    public async Task Cancel_sends_session_cancel_and_a_cancelled_stop_stays_cancel_unknown_and_replays()
    {
        await Ready();
        var env = Env("long");
        var turn = (await adapter.SendAsync(env, default)).NativeId!;
        var prompt = await Prompted("long");
        agent.Update("tool_call");
        Assert.Equal((Outcome.Stale, Outcome.Unsupported), ((await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-turn-9", 0, CancelScope.Session, default)).Outcome,
            (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Turn, default)).Outcome));
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        var note = await agent.Next();
        Assert.Equal(("session/cancel", "sess_1", false), (note.GetProperty("method").GetString(), note.GetProperty("params").GetProperty("sessionId").GetString(), note.TryGetProperty("id", out _)));
        agent.Reply(prompt, """{"stopReason":"cancelled"}""");
        var c = await cancel.WaitAsync(HangGuard);
        Assert.Equal((Outcome.CancelUnknown, S.CancelUnknown, "cancel-unknown-only:no-ownership-proof"), (c.Outcome, c.State, c.Reason));
        Assert.Same(c, await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default));
        Assert.True(await agent.Silent());
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:cancelled"], await Events(4));
        // #10374: the cancelled turn is over, so its runtime-ingested receipt is final (turn-settled), never a turn that stays open.
        Assert.Equal((Outcome.Evidence, S.RuntimeIngested, Receipt.TurnSettled),
            await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State, q.Reason) : default);
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    (WeakReference, Guid, Task<AdapterResult>) Start(Envelope env) =>
        (new(MemoryMarshal.TryGetArray(env.Fields.Payload, out var bytes) ? bytes.Array : null), env.Fields.OperationId, adapter.SendAsync(env, default));
    [Fact]
    public async Task Settled_work_keeps_identity_not_payload_and_custody_is_capped_without_evicting_unsettled_work()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 2);
        await Ready();
        var (payload, id, _) = Start(Env("first"));
        var first = await Prompted("first");
        var second = adapter.SendAsync(Env("second"), default);
        Assert.Equal((Outcome.Refused, true, "backpressure:adapter-capacity"), await adapter.SendAsync(Env("third"), default).WaitAsync(TimeSpan.FromSeconds(2)) is var r ? (r.Outcome, r.ProvenNoEffect, r.Reason) : default);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(id, default) is var q ? (q.Outcome, q.State) : default);
        // A frame still unwinding (the first turn's pump starts the second on the reader thread) may hold a stale reference for a moment.
        for (var i = 0; i < 50 && payload.IsAlive; i++) { await Task.Delay(20); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(payload.IsAlive);
        Assert.False(adapter.SendAsync(Env("third"), default).IsCompleted);
        Assert.Equal(Outcome.Unknown, (await adapter.QueryOutcomeAsync(id, default)).Outcome);
    }
    // #10725 follow-up (QL bdfe71af, 75 receipts never settled): at the cap the oldest settled identity makes room, never the one that just
    // settled. That one's receipt may not have read its end yet, and once forgotten nothing settles it.
    [Fact]
    public async Task At_the_cap_the_oldest_settled_identity_is_evicted_not_the_newest()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 3);
        await Ready();
        async Task<Guid> Run(string text)
        {
            var env = Env(text);
            _ = adapter.SendAsync(env, default);
            agent.Reply(await Prompted(text), """{"stopReason":"end_turn"}""");
            // Each op's own turn end (emitted once settled) before the next is admitted: a late one never lets the next evict around it.
            await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-end:end_turn" && e.OperationId == env.Fields.OperationId).AsTask().WaitAsync(HangGuard);
            Assert.Equal(S.Processed, (await adapter.QueryOutcomeAsync(env.Fields.OperationId, default)).State);
            return env.Fields.OperationId;
        }
        var (a, b, _) = (await Run("a"), await Run("b"), await Run("c"));
        var d = await Run("d"); // evicts a, the oldest
        await Run("e");         // must evict b, the oldest left, not d
        Assert.Equal((Outcome.Unknown, Outcome.Unknown), ((await adapter.QueryOutcomeAsync(a, default)).Outcome, (await adapter.QueryOutcomeAsync(b, default)).Outcome));
        Assert.Equal((Outcome.Evidence, S.Processed), await adapter.QueryOutcomeAsync(d, default) is var q ? (q.Outcome, q.State) : default);
    }
    [Fact]
    public async Task A_response_without_result_or_error_faults_its_request()
    {
        var client = new AcpClient(agent);
        _ = client.RunAsync();
        var call = client.RequestAsync("session/cancel", new AcpCancel("sess_1"), AcpJson.Default.AcpCancel, default);
        agent.Say($$"""{"jsonrpc":"2.0","id":{{(await agent.Next()).GetProperty("id").GetInt64()}}}""");
        await Assert.ThrowsAsync<AcpException>(() => call.WaitAsync(HangGuard));
    }

    // Live-shaped (CLI 1.0.125): the agent's own request id space, a tool call and three offered options.
    void AskPermission(string id = "0", string session = "sess_1", string toolCall = "toolu_1") => agent.Say($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"session/request_permission","params":{"sessionId":"{{{session}}}","toolCall":{"toolCallId":"{{{toolCall}}}","title":"Set-Content probe.txt hi","kind":"execute","status":"pending"},"options":[{"optionId":"allow_once","kind":"allow_once","name":"Allow once"},{"optionId":"allow_always","kind":"allow_always","name":"Always allow"},{"optionId":"reject_once","kind":"reject_once","name":"Deny"}]}}""");
    static Envelope Answer(Guid question, string option, OriginKind origin = OriginKind.Person, Guid? op = null) => Encoding.UTF8.GetBytes(option) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1, Verb.Answer, MessageClass.Normal, Schedule.NextEligibleBoundary, "t", 0, question, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(origin, "pc", null)) : null!;
    async Task<JsonElement> Working(string text = "write it")
    {
        await Ready();
        await adapter.SendAsync(Env(text), default);
        return await Prompted(text);
    }
    async Task<Guid> Asked()
    {
        var question = await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question").AsTask().WaitAsync(HangGuard);
        return question.QuestionId!.Value;
    }

    [Fact]
    public async Task A_permission_request_is_an_open_question_a_person_answers_with_an_offered_option()
    {
        await Ready();
        await adapter.SendAsync(Env("write it"), default);
        await Prompted("write it");
        AskPermission();
        AskPermission(); // a duplicate keeps its mapping
        var q = await Asked();
        Assert.Equal(new HashSet<Guid> { q }, (await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        var shown = adapter.Question(q)!;
        Assert.Equal(("Set-Content probe.txt hi", "execute"), (shown.Title, shown.Kind));
        Assert.Equal<string>(["allow_once", "allow_always", "reject_once"], shown.Options.Select(o => o.Id));

        var answer = Answer(q, "allow_once");
        var result = await adapter.AnswerAsync(q, answer, default);
        Assert.Equal((Outcome.Answered, S.ProviderAdmitted), (result.Outcome, result.State));
        var response = await agent.Next();
        Assert.Equal((0, "selected", "allow_once"), (response.GetProperty("id").GetInt32(),
            response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString(),
            response.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()));
        Assert.Equal(result, await adapter.AnswerAsync(q, answer, default));
        Assert.Equal((Outcome.Refused, true, S.IdentityConflict), await adapter.AnswerAsync(q, Answer(q, "reject_once", op: answer.Fields.OperationId), default)
            is var conflict ? (conflict.Outcome, conflict.ProvenNoEffect, conflict.State) : default);
        Assert.Equal((Outcome.Stale, true), await adapter.AnswerAsync(q, Answer(q, "reject_once"), default) is var again ? (again.Outcome, again.ProvenNoEffect) : default);
        Assert.Null(adapter.Question(q));
        Assert.True(await agent.Silent());
        Assert.Equal((Outcome.Evidence, "allow_once", S.ProviderAdmitted), await adapter.QueryOutcomeAsync(answer.Fields.OperationId, default) is var admitted
            ? (admitted.Outcome, admitted.NativeId, admitted.State) : default);

        // Resolution is the agent's own evidence: its tool call moving on after the response, never the write.
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_1","status":"in_progress"}}}""");
        var resolved = await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question-resolved").AsTask().WaitAsync(HangGuard);
        Assert.Equal((q, answer.Fields.OperationId, S.AnswerResolved), (resolved.QuestionId!.Value, resolved.OperationId!.Value, resolved.State!.Value));
        // The keeper's query sees the same evidence, with the NativeId its journal recorded at admission (headless ask_user Q2).
        Assert.Equal((Outcome.Evidence, "allow_once", S.AnswerResolved), await adapter.QueryOutcomeAsync(answer.Fields.OperationId, default) is var settled
            ? (settled.Outcome, settled.NativeId, settled.State) : default);
    }

    [Fact]
    public async Task A_written_answer_without_the_agents_evidence_is_never_resolved()
    {
        await Ready();
        await adapter.SendAsync(Env("write it"), default);
        await Prompted("write it");
        AskPermission();
        var q = await Asked();
        await adapter.AnswerAsync(q, Answer(q, "allow_once"), default);
        await agent.Next();
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_other","status":"in_progress"}}}""");
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_1","status":"pending"}}}""");
        agent.Close();
        var kinds = await adapter.SubscribeAsync(0, default).Select(e => e.Kind).TakeWhile(k => k != "unknown").ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Contains("question-answered", kinds);
        Assert.DoesNotContain("question-resolved", kinds);
    }

    // N7c1 part 2 (#9730): a permission request's bridge question id is PermissionQuestionId(session, toolCallId), so the host can address it
    // from the tool call it read in the session's events. Scoped to the session: the same tool call id in another session is another question.
    [Fact]
    public async Task A_permission_requests_question_id_is_derived_from_its_session_and_tool_call()
    {
        await Working();
        AskPermission();
        var q = await Asked();
        Assert.Equal(CopilotAcpAdapter.PermissionQuestionId("sess_1", "toolu_1"), q);
        Assert.NotEqual(CopilotAcpAdapter.PermissionQuestionId("sess_2", "toolu_1"), q);
        Assert.NotEqual(CopilotAcpAdapter.FormQuestionId("sess_1", "toolu_1"), q);
    }

    // A request naming no tool call cannot be addressed by the host: it is denied ("cancelled") and asks nothing.
    [Theory]
    [InlineData("""{"title":"Set-Content probe.txt hi","kind":"execute"}""")]
    [InlineData("""{"toolCallId":"","title":"Set-Content probe.txt hi","kind":"execute"}""")]
    public async Task A_permission_request_with_no_tool_call_is_denied_and_asks_nothing(string toolCall)
    {
        await Working();
        agent.Say($$$$"""{"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{{{{toolCall}}}},"options":[{"optionId":"allow_once","kind":"allow_once","name":"Allow once"}]}}""");
        var response = await agent.Next();
        Assert.Equal((0, "cancelled"), (response.GetProperty("id").GetInt32(), response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    // Another request for the same tool call, open or answered, cannot be told apart by the host: it is denied, and the first stays as it was.
    [Fact]
    public async Task A_second_permission_request_for_the_same_tool_call_is_denied()
    {
        await Working();
        AskPermission("0");
        var q = await Asked();
        AskPermission("1");
        var response = await agent.Next();
        Assert.Equal((1, "cancelled"), (response.GetProperty("id").GetInt32(), response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal(new HashSet<Guid> { q }, (await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
        Assert.Equal(0, (await agent.Next()).GetProperty("id").GetInt32());
        AskPermission("2");
        Assert.Equal((2, "cancelled"), await agent.Next() is var again ? (again.GetProperty("id").GetInt32(), again.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()) : default);
    }

    // N7c1 (#9730): the host answers an approval as the form {"decision":"approve"|"deny"}; it selects the offered allow_once or reject_once
    // option. A decision naming no such option, or any other field or value, has no effect and leaves the question open.
    [Theory]
    [InlineData("""{"decision":"approve"}""", "allow_once")]
    [InlineData("""{"decision":"deny"}""", "reject_once")]
    [InlineData("""{"decision":"maybe"}""", null)]
    [InlineData("""{"decision":"approve","also":"x"}""", null)]
    [InlineData("""{"choice":"approve"}""", null)]
    [InlineData("""{"decision":true}""", null)]
    public async Task A_hosts_approve_or_deny_selects_the_offered_once_option(string payload, string? option)
    {
        await Working();
        AskPermission();
        var q = await Asked();
        var result = await adapter.AnswerAsync(q, Answer(q, payload), default);
        if (option is null)
        {
            Assert.Equal((Outcome.Refused, true), (result.Outcome, result.ProvenNoEffect));
            Assert.NotNull(adapter.Question(q));
            Assert.True(await agent.Silent());
            return;
        }
        Assert.Equal(Outcome.Answered, result.Outcome);
        var response = await agent.Next();
        Assert.Equal(("selected", option), (response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString(),
            response.GetProperty("result").GetProperty("outcome").GetProperty("optionId").GetString()));
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("deny")]
    public async Task A_hosts_decision_with_no_matching_once_option_fails_closed(string decision)
    {
        await Working();
        agent.Say("""{"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"toolu_1","title":"Set-Content probe.txt hi","kind":"execute"},"options":[{"optionId":"allow_always","kind":"allow_always","name":"Always allow"},{"optionId":"reject_always","kind":"reject_always","name":"Never"}]}}""");
        var q = await Asked();
        var result = await adapter.AnswerAsync(q, Answer(q, $$"""{"decision":"{{decision}}"}"""), default);
        Assert.Equal((Outcome.Refused, true), (result.Outcome, result.ProvenNoEffect));
        Assert.NotNull(adapter.Question(q));
        Assert.True(await agent.Silent());
    }

    [Theory]
    [InlineData("unknown-question")]
    [InlineData("not-offered")]
    [InlineData("agent")]
    public async Task An_answer_that_cannot_apply_has_no_effect_and_leaves_the_question_open(string kind)
    {
        await Working();
        AskPermission();
        var q = await Asked();
        var result = kind switch
        {
            "unknown-question" => await adapter.AnswerAsync(Guid.NewGuid(), Answer(q, "allow_once"), default),
            "not-offered" => await adapter.AnswerAsync(q, Answer(q, "allow_forever"), default),
            _ => await adapter.AnswerAsync(q, Answer(q, "allow_once", OriginKind.Agent), default),
        };
        Assert.True(result.ProvenNoEffect);
        Assert.NotEqual(Outcome.Answered, result.Outcome);
        Assert.NotNull(adapter.Question(q));
        Assert.True(await agent.Silent());
    }

    [Fact]
    public async Task Past_the_open_question_cap_a_request_fails_closed_and_no_open_question_is_evicted()
    {
        var other = new FakeAgent();
        var capped = new CopilotAcpAdapter(new AcpClient(other), @"C:\work", capacity: 1);
        var negotiate = capped.NegotiateAsync(default);
        other.Reply(await other.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        other.Reply(await other.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await capped.SendAsync(Env("work"), default);
        await other.Next();
        other.Say("""{"jsonrpc":"2.0","id":1,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"t1","title":"one"},"options":[{"optionId":"allow_once"}]}}""");
        var first = (await capped.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question").AsTask().WaitAsync(HangGuard)).QuestionId;
        other.Say("""{"jsonrpc":"2.0","id":2,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"t2","title":"two"},"options":[{"optionId":"allow_once"}]}}""");
        var refused = await other.Next();
        Assert.Equal((2, "cancelled"), (refused.GetProperty("id").GetInt32(), refused.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal(new HashSet<Guid> { first!.Value }, (await capped.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    [Fact]
    public async Task A_cancel_given_up_before_it_starts_leaves_the_question_open_and_answerable()
    {
        await Ready();
        var admitted = await adapter.SendAsync(Env("write it"), default);
        await Prompted("write it");
        AskPermission();
        var q = await Asked();
        using var gaveUp = new CancellationTokenSource();
        gaveUp.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, gaveUp.Token));
        Assert.True(await agent.Silent());
        Assert.NotNull(adapter.Question(q));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
    }

    [Fact]
    public async Task Cancel_answers_a_pending_permission_request_cancelled_before_cancelling_the_turn()
    {
        await Ready();
        var admitted = await adapter.SendAsync(Env("write it"), default);
        var prompt = await Prompted("write it");
        AskPermission("7");
        var q = await Asked();
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, admitted.NativeId!, 0, CancelScope.Session, default);
        var first = await agent.Next();
        Assert.Equal((7, "cancelled"), (first.GetProperty("id").GetInt32(), first.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal("session/cancel", (await agent.Next()).GetProperty("method").GetString());
        AskPermission("8"); // arrives while the turn is being cancelled: answered cancelled, never opened
        var late = await agent.Next();
        Assert.Equal((8, "cancelled"), (late.GetProperty("id").GetInt32(), late.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        agent.Reply(prompt, """{"stopReason":"cancelled"}""");
        await cancel.WaitAsync(HangGuard);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);
    }

    [Fact]
    public async Task Questions_close_with_the_transport_and_ids_never_collide_across_incarnations()
    {
        await Working();
        AskPermission("0", "another-session");
        AskPermission("0");
        var q = await Asked();
        Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);

        var other = new FakeAgent();
        var second = new CopilotAcpAdapter(new AcpClient(other), @"C:\work");
        var negotiate = second.NegotiateAsync(default);
        other.Reply(await other.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        other.Reply(await other.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await second.SendAsync(Env("work"), default);
        await other.Next();
        other.Say("""{"jsonrpc":"2.0","id":0,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"t1","title":"one"},"options":[{"optionId":"allow_once"}]}}""");
        var q2 = (await second.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question").AsTask().WaitAsync(HangGuard)).QuestionId;
        Assert.NotEqual(q, q2);

        agent.Close();
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "question-closed").AsTask().WaitAsync(HangGuard);
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);
    }

    // Live-shaped (CLI 1.0.127, ask_user once forms are offered): an enum field and the ask_user call's own id.
    void AskForm(string id = "9", string rest = ""","mode":"form","toolCallId":"toolu_9","message":"Tea or coffee?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string","enum":["tea","coffee"]}}}""") =>
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{id}}},"method":"elicitation/create","params":{"sessionId":"sess_1"{{{rest}}}}}""");

    // Copilot gives its model ask_user only to a client offering forms. Offered, ask_user's elicitation is an open question named by its
    // session and tool call (as the host names it from the events), answered with the form's own fields; anything else has no effect.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Forms_are_offered_only_when_asked_and_a_form_is_a_question_answered_with_its_fields(bool forms)
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: forms);
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        var caps = init.GetProperty("params").GetProperty("clientCapabilities");
        Assert.Equal(forms, caps.TryGetProperty("elicitation", out var e) && e.GetProperty("form").ValueKind == JsonValueKind.Object);
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await adapter.SendAsync(Env("ask me"), default);
        await Prompted("ask me");
        Assert.Null(adapter.OpenForm);
        AskForm();
        if (!forms)
        {
            var refused = await agent.Next();
            Assert.Equal((9, -32601), (refused.GetProperty("id").GetInt32(), refused.GetProperty("error").GetProperty("code").GetInt32()));
            Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
            return;
        }
        var q = await Asked();
        Assert.Equal(CopilotAcpAdapter.FormQuestionId("sess_1", "toolu_9"), q);
        // N6b (#8288 row 6): the form open is the session's open question (keeper.turn openQuestion) until it is answered.
        Assert.Equal(q, adapter.OpenForm);
        var shown = adapter.Question(q)!;
        Assert.Equal(("Tea or coffee?", "form", 0), (shown.Title, shown.Kind, shown.Options.Count));
        Assert.Equal<string>(["drink"], shown.Fields!);

        foreach (var wrong in new[] { "tea", """{"food":"cake"}""", "[]" })
        {
            var no = await adapter.AnswerAsync(q, Answer(q, wrong), default);
            Assert.Equal((Outcome.Refused, true), (no.Outcome, no.ProvenNoEffect));
        }
        Assert.True(await agent.Silent());
        var answer = Answer(q, """{"drink":"tea"}""");
        Assert.Equal((Outcome.Answered, S.ProviderAdmitted), await adapter.AnswerAsync(q, answer, default) is var r ? (r.Outcome, r.State) : default);
        var response = await agent.Next();
        Assert.Equal((9, "accept", "tea"), (response.GetProperty("id").GetInt32(), response.GetProperty("result").GetProperty("action").GetString(),
            response.GetProperty("result").GetProperty("content").GetProperty("drink").GetString()));
        Assert.Null(adapter.Question(q));
        Assert.Null(adapter.OpenForm);
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"toolu_9","status":"completed"}}}""");
        var resolved = await adapter.SubscribeAsync(0, default).FirstAsync(x => x.Kind == "question-resolved").AsTask().WaitAsync(HangGuard);
        Assert.Equal((q, answer.Fields.OperationId), (resolved.QuestionId!.Value, resolved.OperationId!.Value));
    }

    // N6 (#8288 row 6, Eng m1040): an answer is checked against the form's restricted schema before it is written: every required field, each
    // value of its field's type, and a choice only among the offered values. Anything else is refused with no effect, so the agent is never
    // sent content its own schema rejects.
    [Fact]
    public async Task A_forms_answer_must_fit_its_schema()
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: true);
        await Working();
        AskForm("9", """
            ,"mode":"form","toolCallId":"toolu_9","message":"Set up?","requestedSchema":{"type":"object","properties":{
            "name":{"type":"string"},"port":{"type":"integer"},"ratio":{"type":"number"},"log":{"type":"boolean"},
            "drink":{"type":"string","oneOf":[{"const":"tea","title":"Tea"},{"const":"coffee","title":"Coffee"}]},
            "tags":{"type":"array","items":{"anyOf":[{"const":"a","title":"A"},{"const":"b","title":"B"}]}},
            "colors":{"type":"array","items":{"type":"string","enum":["red","blue"]}},"when":{"type":"string","format":"_epoch"}},"required":["name"]}
            """.ReplaceLineEndings(""));
        var q = await Asked();
        foreach (var wrong in new[] { """{"port":1}""", """{"name":1}""", """{"name":"x","port":"1"}""", """{"name":"x","port":1.5}""",
            """{"name":"x","ratio":"2"}""", """{"name":"x","log":"yes"}""", """{"name":"x","drink":"milk"}""", """{"name":"x","tags":"a"}""",
            """{"name":"x","tags":["c"]}""", """{"name":"x","colors":["red",1]}""", """{"name":null}""" })
        {
            var no = await adapter.AnswerAsync(q, Answer(q, wrong), default);
            Assert.Equal((Outcome.Refused, true), (no.Outcome, no.ProvenNoEffect));
        }
        Assert.True(await agent.Silent());
        var fits = """{"name":"x","port":8080,"ratio":0.5,"log":true,"drink":"tea","tags":["a","b"],"colors":[],"when":"now"}""";
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, fits), default)).Outcome);
        var content = (await agent.Next()).GetProperty("result").GetProperty("content");
        Assert.Equal((8080, "tea"), (content.GetProperty("port").GetInt32(), content.GetProperty("drink").GetString()));
    }

    // No form is ever left unanswered: one the host could not name or show is cancelled, a mode not offered is invalid, and one its turn
    // outlived is cancelled when the turn ends.
    [Theory]
    [InlineData("no-tool-call", ""","mode":"form","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}}}""")]
    [InlineData("no-fields", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{}}""")]
    [InlineData("no-message", ""","mode":"form","toolCallId":"toolu_9","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}}}""")]
    // N6 (#8288 row 6): a schema outside the RFD's restricted subset is never shown as a form.
    [InlineData("schema-not-object", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"array","properties":{"drink":{"type":"string"}}}""")]
    [InlineData("schema-untyped", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"properties":{"drink":{"type":"string"}}}""")]
    [InlineData("field-nested", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"object","properties":{}}}}""")]
    [InlineData("field-unknown-type", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"_cup"}}}""")]
    [InlineData("field-untyped", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{}}}""")]
    [InlineData("enum-not-strings", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string","enum":[1,2]}}}""")]
    [InlineData("array-free-items", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"array","items":{"type":"string"}}}}""")]
    [InlineData("required-unknown", ""","mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}},"required":["food"]}""")]
    [InlineData("url", ""","mode":"url","elicitationId":"e1","url":"https://example.invalid/","message":"Sign in","n":1""")]
    [InlineData("turn-end", null)]
    [InlineData("request-scoped", null)]
    public async Task A_form_that_cannot_be_asked_or_that_its_turn_outlived_is_still_answered(string how, string? rest)
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: true);
        var prompt = await Working();
        if (how == "request-scoped")
        {
            agent.Say("""{"jsonrpc":"2.0","id":9,"method":"elicitation/create","params":{"requestId":1,"mode":"form","toolCallId":"toolu_9","message":"Tea?","requestedSchema":{"type":"object","properties":{"drink":{"type":"string"}}}}}""");
        }
        else if (rest is null) { AskForm(); await Asked(); agent.Reply(prompt, """{"stopReason":"end_turn"}"""); }
        else { AskForm("9", rest); }
        var response = await agent.Next();
        Assert.Equal(9, response.GetProperty("id").GetInt32());
        if (how == "url") { Assert.Equal(-32602, response.GetProperty("error").GetProperty("code").GetInt32()); }
        else { Assert.Equal("cancel", response.GetProperty("result").GetProperty("action").GetString()); }
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    // A duplicate of the open request keeps it; another request for the same tool call, open or answered, is one the host could not tell
    // apart from it, so it is cancelled rather than left waiting.
    [Fact]
    public async Task Another_form_for_the_same_tool_call_is_cancelled_and_a_duplicate_keeps_the_open_one()
    {
        adapter = new(new AcpClient(agent), @"C:\work", forms: true);
        await Working();
        AskForm();
        var q = await Asked();
        AskForm();
        Assert.True(await agent.Silent());
        AskForm("10");
        var second = await agent.Next();
        Assert.Equal((10, "cancel"), (second.GetProperty("id").GetInt32(), second.GetProperty("result").GetProperty("action").GetString()));
        Assert.Equal(q, Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, """{"drink":"tea"}"""), default)).Outcome);
        Assert.Equal(9, (await agent.Next()).GetProperty("id").GetInt32());
        AskForm("11");
        Assert.Equal(11, (await agent.Next()).GetProperty("id").GetInt32());
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    // ACP's permission toolCall is a ToolCallUpdate: only its id is required. What the turn's tool_call said fills in what it would allow.
    [Fact]
    public async Task An_id_only_permission_request_shows_what_the_tool_call_reported()
    {
        await Working();
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call","toolCallId":"tool","title":"Delete project directory","kind":"delete","status":"pending"}}}""");
        agent.Say("""{"jsonrpc":"2.0","id":3,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"tool"},"options":[{"optionId":"allow_once","kind":"allow_once","name":"Allow once"}]}}""");
        var shown = adapter.Question(await Asked())!;
        Assert.Equal(("Delete project directory", "delete"), (shown.Title, shown.Kind));
    }

    // Each row leads with its own short name: xunit cuts long strings to 50 characters, and rows sharing a display name can't be retried (#9820).
    [Theory]
    [InlineData("unknown-tool-call", """{"toolCallId":"unknown"},"options":[{"optionId":"allow_once"}]""")]
    [InlineData("no-options", """{"toolCallId":"t","title":"rm"},"options":[]""")]
    [InlineData("option-without-id", """{"toolCallId":"t","title":"rm"},"options":[{"name":"Allow"}]""")]
    public async Task A_request_that_cannot_say_what_it_would_allow_or_offers_no_usable_option_fails_closed(string why, string rest)
    {
        _ = why;
        await Working();
        agent.Say("""{"jsonrpc":"2.0","id":4,"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":""" + rest + "}}");
        var response = await agent.Next();
        Assert.Equal((4, "cancelled"), (response.GetProperty("id").GetInt32(), response.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    [Fact]
    public async Task A_question_its_turn_outlived_is_closed_and_no_longer_answerable()
    {
        var prompt = await Working();
        AskPermission("7");
        var q = await Asked();
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind.StartsWith("turn-end:", StringComparison.Ordinal)).AsTask().WaitAsync(HangGuard);
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal((Outcome.Stale, true), await adapter.AnswerAsync(q, Answer(q, "allow_once"), default) is var late ? (late.Outcome, late.ProvenNoEffect) : default);
        Assert.True(await agent.Silent());
    }

    [Fact]
    public async Task A_replayed_request_never_reopens_a_question_already_answered()
    {
        await Working();
        AskPermission("7");
        var q = await Asked();
        await adapter.AnswerAsync(q, Answer(q, "allow_once"), default);
        await agent.Next();
        AskPermission("7");
        Assert.True(await agent.Silent());
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
        Assert.True(await agent.Silent());
    }

    [Fact]
    public async Task Refused_requests_never_crowd_out_the_record_of_an_answered_question()
    {
        await Working();
        AskPermission("7");
        var q = await Asked();
        await adapter.AnswerAsync(q, Answer(q, "allow_once"), default);
        await agent.Next();
        for (var i = 100; i < 100 + CopilotAcpAdapter.Capacity + 5; i++)
        {
            agent.Say($$$"""{"jsonrpc":"2.0","id":{{{i}}},"method":"session/request_permission","params":{"sessionId":"sess_1","toolCall":{"toolCallId":"x"},"options":[{"optionId":"allow_once"}]}}""");
        }
        AskPermission("7");
        await adapter.NegotiateAsync(default);
        await Task.Delay(200);
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "reject_once"), default)).Outcome);
    }

    [Fact]
    public async Task A_native_id_reused_in_a_later_turn_is_a_different_question()
    {
        var prompt = await Working("first");
        AskPermission("7");
        var first = await Asked();
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        await agent.Next(); // the closed question's "cancelled"
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
        AskPermission("7", toolCall: "toolu_2");
        var second = (await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "question").Skip(1).FirstAsync().AsTask().WaitAsync(HangGuard)).QuestionId!.Value;
        Assert.NotEqual(first, second);
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(first, Answer(first, "allow_once"), default)).Outcome);
        Assert.NotNull(adapter.Question(second));
    }

    [Fact]
    public async Task A_finished_turns_cancelled_responses_reach_the_agent_before_the_next_prompt()
    {
        var prompt = await Working("first");
        AskPermission("7");
        await Asked();
        var next = adapter.SendAsync(Env("second"), default);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await next.WaitAsync(HangGuard)).Outcome);
    }

    // #8288 row 1 (N1a): a turn the runtime starts itself (a /every or /after scheduled prompt, background completion) is a turn too.
    // Live-shaped (CLI 1.0.128 probe): github.com/copilot/sessionEvent notifications the client subscribed to at initialize.
    void Runtime(string type, string data = "{}", string session = "sess_1", string? agentId = null) => agent.Say(
        $$$"""{"jsonrpc":"2.0","method":"github.com/copilot/sessionEvent","params":{"sessionId":"{{{session}}}","type":"{{{type}}}","timestamp":"2026-12-17T16:24:31.355Z","data":{{{data}}}{{{(agentId is null ? "" : $",\"agentId\":\"{agentId}\"")}}}}}""");

    [Fact]
    public async Task Initialize_subscribes_to_the_runtimes_turn_events_as_an_automated_client()
    {
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        var meta = init.GetProperty("params").GetProperty("clientCapabilities").GetProperty("_meta").GetProperty("github.com/copilot");
        Assert.Equal<string>(["assistant.turn_start", "assistant.idle", "session.idle", "subagent.started", "subagent.completed", "subagent.failed",
            "session.schedule_created", "user.message", "assistant.usage"], meta.GetProperty("events").EnumerateArray().Select(e => e.GetString()!));
        Assert.Equal(JsonValueKind.False, meta.GetProperty("interactive").ValueKind);
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
    }

    // #9730 N7a (#8288 row 7): read-only shell commands are approved without asking, through Copilot's ACP opt-in; the runtime echoes the
    // effective value, and a runtime that leaves it off (or does not say) is logged once as not confirming it; whether its commands then ask
    // depends on the launch (AllowAll passes --allow-all regardless).
    [Theory]
    [InlineData("""{"github.com/copilot":{"approveReadOnlyShellCommands":true}}""", true, null)]
    [InlineData("""{"github.com/copilot":{"approveReadOnlyShellCommands":false}}""", false, "false")]
    [InlineData("{}", false, "absent")]
    public async Task Initialize_opts_in_to_approving_read_only_shell_commands_and_logs_once_when_the_runtime_leaves_it_off(string echo, bool on, string? logged)
    {
        var log = new List<string>();
        adapter = new(new AcpClient(agent), @"C:\work") { Log = log.Add };
        var negotiate = adapter.NegotiateAsync(default);
        var init = await agent.Next();
        var meta = init.GetProperty("params").GetProperty("clientCapabilities").GetProperty("_meta").GetProperty("github.com/copilot");
        Assert.Equal(JsonValueKind.True, meta.GetProperty("approveReadOnlyShellCommands").ValueKind);
        agent.Reply(init, """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[],"_meta":""" + echo + "}");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        await adapter.NegotiateAsync(default);
        Assert.Equal(on, adapter.ApprovesReadOnlyShell);
        if (logged is null) { Assert.Empty(log); }
        else { Assert.Contains($"approveReadOnlyShellCommands: {logged}", Assert.Single(log)); }
    }

    [Fact]
    public async Task A_turn_the_runtime_starts_holds_prompts_until_it_settles_and_is_reported_as_a_turn()
    {
        await Ready();
        // Not ours: another session's turn and a subagent's turn never start one.
        Runtime("assistant.turn_start", """{"turnId":"0"}""", session: "sess_2");
        Runtime("assistant.turn_start", """{"turnId":"0"}""", agentId: "sub-1");
        Runtime("assistant.turn_start", """{"turnId":"0","interactionId":"i1","agentMode":"interactive"}""");
        Runtime("assistant.turn_start", """{"turnId":"1"}"""); // a run has several model turns: still one runtime turn
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard);
        var held = adapter.SendAsync(Env("after"), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.Equal(("acp-run-1", 1), adapter.Running is { } r ? (r.Turn, r.Held) : default);
        Assert.Equal(("acp-run-1", 1), adapter.TurnReport is { } t ? (t.Turn, t.Held) : default);
        Assert.Equal("acp-run-1", (await adapter.NegotiateAsync(default)).Snapshot.TurnId);
        Assert.Equal(Outcome.Stale, (await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-run-1", 0, CancelScope.Session, default)).Outcome);
        Runtime("assistant.idle", "{}", agentId: "sub-1");
        Assert.True(await agent.Silent());
        Runtime("assistant.idle");
        var prompt = await Prompted("after");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        var events = await adapter.SubscribeAsync(0, default).Where(e => e.Kind != "background").Take(5).ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:idle", "turn-start", "turn-end:end_turn"], events.Select(e => e.Kind));
        Assert.Equal(("acp-run-1", "acp-run-1", "acp-turn-1"), (events[1].TurnId, events[2].TurnId, events[3].TurnId));
        Assert.Null(events[1].OperationId);
    }

    [Fact]
    public async Task The_runtimes_turn_events_during_our_own_prompt_are_that_prompts_turn()
    {
        var prompt = await Working("mine");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Runtime("assistant.idle");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
        Assert.Null(adapter.Running);
        await adapter.SendAsync(Env("next"), default);
        await Prompted("next");
    }

    // #8288 row 1 (N1b): the runtime's schedules are raised for the ledger, during our own turn as well, and never another session's or a subagent's.
    [Fact]
    public async Task The_runtimes_schedules_and_their_fires_are_raised_for_the_ledger()
    {
        var seen = new List<AgentBridge.Inbox.Keeper.ScheduleNotice>();
        adapter.Scheduled += n => { lock (seen) { seen.Add(n); } };
        var prompt = await Working("/every 1h report");
        Runtime("session.schedule_created", """{"id":1,"intervalMs":3600000,"prompt":"report","recurring":true,"origin":"user"}""");
        Runtime("session.schedule_created", """{"id":2,"prompt":"tidy","selfPaced":true}"""); // self-paced without the recurring flag is still recurring
        Runtime("session.schedule_created", """{"id":3,"intervalMs":60000,"prompt":"x","recurring":false}""", session: "sess_2");
        Runtime("session.schedule_created", """{"id":4,"intervalMs":60000,"prompt":"x","recurring":false}""", agentId: "sub-1");
        Runtime("session.schedule_created", """{"id":5,"recurring":false}"""); // no prompt, no interval: not a schedule
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
        Runtime("user.message", """{"content":"report","source":"schedule-1"}""");
        Runtime("user.message", """{"content":"hi","source":"user"}""");
        Runtime("user.message", """{"content":"x","source":"schedule-+1"}""");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start" && e.TurnId == "acp-run-1").AsTask().WaitAsync(HangGuard);
        lock (seen)
        {
            Assert.Equal<string>(["1 made report 3600000 recurring", "2 made tidy  recurring", "1 fired   once"],
                seen.Select(n => $"{n.RuntimeId} {(n.Fired ? "fired" : "made")} {n.Prompt} {n.IntervalMs} {(n.Recurring ? "recurring" : "once")}"));
            Assert.All(seen, n => Assert.Equal(("sess_1", adapter.RuntimeEpoch), (n.Session, n.Epoch)));
        }
    }

    // #8353 keeper-turn-never-ends (CLI 1.0.129 probe): with background work left running, the CLI holds the prompt's response until session.idle,
    // which may never come; the prompt's own top-level assistant.idle ends its turn after IdleSettleAfter, and the late response is ignored.
    async Task<(JsonElement Prompt, Guid Op)> Idled(string text, Action<Func<Task>>? settleRuns = null)
    {
        Clocked();
        if (settleRuns is not null) { adapter.SettleRuns = settleRuns; }
        await Ready();
        var env = Env(text);
        await adapter.SendAsync(env, default);
        var prompt = await Prompted(text);
        agent.Update("agent_message_chunk");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "ingested").AsTask().WaitAsync(HangGuard);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Runtime("assistant.idle");
        return (prompt, env.Fields.OperationId);
    }

    [Fact]
    public async Task Our_prompts_idle_ends_its_turn_when_its_response_is_held_for_background_work()
    {
        var (first, op) = await Idled("first");
        var held = adapter.SendAsync(Env("second"), default);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        settle.SetResult();
        var second = await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"cancelled"}"""); // what the CLI answers the held prompt when the next one goes
        agent.Reply(second, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:idle-unanswered", "turn-start", "turn-end:end_turn"], await Events(6));
        Assert.Null(adapter.Running);
        // Settled without its response: nothing proves the input was processed, but the turn is over, so the receipt is final (idle-settled).
        Assert.Equal((Outcome.Evidence, S.RuntimeIngested, Receipt.IdleSettled),
            await adapter.QueryOutcomeAsync(op, default) is var q ? (q.Outcome, q.State, q.Reason) : default);
    }

    // #8442: the prompt's whole turn, idle included, can be read before its write completes; that idle still settles the turn.
    [Fact]
    public async Task Our_prompts_idle_read_while_its_write_completes_still_ends_its_turn()
    {
        Clocked();
        await Ready();
        agent.OnPrompt = () =>
        {
            agent.Update("agent_message_chunk");
            Runtime("assistant.turn_start", """{"turnId":"0"}""");
            Runtime("assistant.idle");
            agent.Say("""{"jsonrpc":"2.0","method":"_ping"}""");
        };
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        var held = adapter.SendAsync(Env("second"), default);
        (await clock.Pending(CopilotAcpAdapter.IdleSettleAfter)).SetResult();
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        agent.Reply(first, """{"stopReason":"cancelled"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:idle-unanswered", "turn-start"], await Events(5));
    }

    [Fact]
    public async Task Another_model_turn_after_our_prompts_idle_keeps_its_turn_open()
    {
        var (first, op) = await Idled("first");
        var held = adapter.SendAsync(Env("second"), default);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        Assert.True(adapter.Ending); // what a steer reads (#8143): this turn may end at any moment
        Runtime("assistant.turn_start", """{"turnId":"1"}""");
        await Task.Run(async () => { while (adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // the new model turn clears it
        Runtime("assistant.idle");
        var later = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter, nth: 1); // both seen, in order
        Assert.True(adapter.Ending);
        settle.SetResult();
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.True(later.Task.IsCanceled);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // Q17 #8442: an idle's generation is taken when the idle is read, under the gate, so a settle that starts only after a later model
    // turn's start is not that turn's idle and does not end it.
    [Fact]
    public async Task A_settle_that_starts_after_a_later_model_turn_does_not_end_it()
    {
        var runs = new List<Func<Task>>();
        var (first, _) = await Idled("first", run => { lock (runs) { runs.Add(run); } });
        var held = adapter.SendAsync(Env("second"), default);
        await Task.Run(async () => { while (!adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // the idle is read
        Runtime("assistant.turn_start", """{"turnId":"1"}""");
        await Task.Run(async () => { while (adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // then the new model turn
        Func<Task> settle;
        lock (runs) { settle = Assert.Single(runs); }
        _ = Task.Run(settle);
        (await clock.Pending(CopilotAcpAdapter.IdleSettleAfter)).SetResult();
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // Q25 #9644 P1: a model turn's start read as the idle settles its turn is the runtime's turn, never our ended one's, so held mail waits
    // for its idle.
    [Fact]
    public async Task A_model_turn_starting_as_our_idle_settles_holds_mail_until_its_idle()
    {
        var (first, _) = await Idled("first");
        adapter.Settled = async () =>
        {
            Runtime("assistant.turn_start", """{"turnId":"1"}""");
            agent.Say("""{"jsonrpc":"2.0","method":"_ping"}""");
            while (agent.Pending > 0) { await Task.Delay(5); } // the start was handled before the ping was read
        };
        var held = adapter.SendAsync(Env("second"), default);
        (await clock.Pending(CopilotAcpAdapter.IdleSettleAfter)).SetResult();
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:idle-unanswered", "turn-start"], await Events(5));
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Runtime("assistant.idle");
        await Prompted("second");
        agent.Reply(first, """{"stopReason":"cancelled"}""");
    }

    // Q25 #9644 P1 (2): a settle that runs while a model turn's start is between its gate holds never ends our turn under it.
    [Fact]
    public async Task A_settle_between_a_model_turns_start_holds_does_not_end_our_turn()
    {
        var runs = new List<Func<Task>>();
        var (first, _) = await Idled("first", run => { lock (runs) { runs.Add(run); } });
        await Task.Run(async () => { while (!adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // the idle is read
        var held = adapter.SendAsync(Env("second"), default);
        Func<Task> settle;
        lock (runs) { settle = Assert.Single(runs); }
        var paused = new TaskCompletionSource();
        adapter.Paused = type =>
        {
            if (type != "assistant.turn_start") { return; }
            adapter.Paused = null;
            var settled = Task.Run(settle);
            clock.Pending(CopilotAcpAdapter.IdleSettleAfter).WaitAsync(HangGuard).GetAwaiter().GetResult().SetResult();
            settled.WaitAsync(HangGuard).GetAwaiter().GetResult();
            paused.SetResult();
        };
        Runtime("assistant.turn_start", """{"turnId":"1"}""");
        await paused.Task.WaitAsync(HangGuard);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // CCR #9644 P1: mail offered while a runtime turn's start is between its gate holds waits for that turn; it is never written as ours.
    [Fact]
    public async Task Mail_offered_between_a_runtime_turns_start_holds_waits_for_that_turn()
    {
        await Ready();
        Task<AdapterResult>? held = null;
        adapter.Paused = type =>
        {
            if (type != "assistant.turn_start") { return; }
            adapter.Paused = null;
            Volatile.Write(ref held, adapter.SendAsync(Env("mail"), default));
        };
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref held) is not null, HangGuard));
        Assert.True(SpinWait.SpinUntil(() => adapter.Running is not null, HangGuard));
        Assert.True(await agent.Silent() && !held!.IsCompleted);
        Assert.Equal("acp-run-1", adapter.Running?.Turn);
        Runtime("assistant.idle");
        await Prompted("mail");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
    }

    // #9644 review: a repeated idle supersedes the earlier one in its first gate hold, so the earlier grace expiring between its holds never
    // ends our turn and releases held mail.
    [Fact]
    public async Task A_repeated_idle_between_its_holds_keeps_our_turn_until_its_own_grace()
    {
        var runs = new List<Func<Task>>();
        var (first, _) = await Idled("first", run => { lock (runs) { runs.Add(run); } });
        await Task.Run(async () => { while (!adapter.Ending) { await Task.Delay(5); } }).WaitAsync(HangGuard); // the idle is read
        var held = adapter.SendAsync(Env("second"), default);
        Func<Task> settle;
        lock (runs) { settle = Assert.Single(runs); }
        var paused = new TaskCompletionSource();
        adapter.Paused = type =>
        {
            if (type != "assistant.idle") { return; }
            adapter.Paused = null;
            var settled = Task.Run(settle);
            clock.Pending(CopilotAcpAdapter.IdleSettleAfter).WaitAsync(HangGuard).GetAwaiter().GetResult().SetResult();
            settled.WaitAsync(HangGuard).GetAwaiter().GetResult();
            paused.SetResult();
        };
        Runtime("assistant.idle");
        await paused.Task.WaitAsync(HangGuard);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // #9644 review: a model turn's start read while our prompt is still writing clears that write's early idle in its first hold, so the write
    // completing before its last hold never settles our turn on that stale idle.
    [Fact]
    public async Task A_model_turn_starting_during_our_write_never_settles_on_its_stale_early_idle()
    {
        Clocked();
        var runs = new List<Func<Task>>();
        adapter.SettleRuns = run => { lock (runs) { runs.Add(run); } };
        await Ready();
        agent.OnPrompt = () =>
        {
            agent.Update("agent_message_chunk");
            Runtime("assistant.turn_start", """{"turnId":"0"}""");
            Runtime("assistant.idle");
            Runtime("assistant.turn_start", """{"turnId":"1"}""");
        };
        Task<AdapterResult>? held = null;
        var starts = 0;
        var paused = new TaskCompletionSource();
        adapter.Paused = type =>
        {
            if (type != "assistant.turn_start" || ++starts < 2) { return; }
            adapter.Paused = null;
            Assert.True(SpinWait.SpinUntil(() => adapter.Running is not null, HangGuard)); // the write completes between this start's holds
            Volatile.Write(ref held, adapter.SendAsync(Env("second"), default));
            Func<Task>? settle;
            lock (runs) { settle = runs.FirstOrDefault(); }
            if (settle is not null)
            {
                var settled = Task.Run(settle);
                clock.Pending(CopilotAcpAdapter.IdleSettleAfter).WaitAsync(HangGuard).GetAwaiter().GetResult().SetResult();
                settled.WaitAsync(HangGuard).GetAwaiter().GetResult();
            }
            paused.SetResult();
        };
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        await paused.Task.WaitAsync(HangGuard);
        Assert.True(await agent.Silent() && !Volatile.Read(ref held)!.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    [Fact]
    public async Task Our_prompts_response_within_the_grace_ends_its_turn_once()
    {
        var (first, op) = await Idled("first");
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        await settle.Task.ContinueWith(_ => { }).WaitAsync(HangGuard); // cancelled by the turn's end
        Assert.True(settle.Task.IsCanceled);
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "turn-end:end_turn", "turn-start"], await Events(5));
    }

    // A malformed answer to our prompt proves nothing (the op reconciles) but leaves the turn to its idle, which still settles it (#8353).
    [Fact]
    public async Task A_malformed_answer_leaves_the_turn_to_its_idle_which_settles_it()
    {
        var (first, op) = await Idled("first");
        var held = adapter.SendAsync(Env("second"), default);
        var settle = await clock.Pending(CopilotAcpAdapter.IdleSettleAfter);
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{first.GetProperty("id").GetInt64()}}}}""");
        Assert.Equal("unknown", (await Events(4))[^1]);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        settle.SetResult();
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "unknown", "turn-end:idle-unanswered", "turn-start"], await Events(6));
    }

    // A tool call read while the prompt write completes is that turn's: it still pauses the silent bound once the write has.
    [Fact]
    public async Task A_tool_call_read_during_the_prompt_write_pauses_the_silent_bound()
    {
        Clocked();
        await Ready();
        agent.OnPrompt = () => agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Build","kind":"execute","status":"in_progress"}}}""");
        await adapter.SendAsync(Env("first"), default);
        await Prompted("first");
        Assert.True(await agent.Silent());
        await Quiet(TurnSettle.SilentAfter + TimeSpan.FromMinutes(1));
        Assert.Null(await Silent());
    }

    // A prompt fault and the turn's silence are kept apart: neither hides, replaces nor clears the other (Fable P2 on #8461).
    [Fact]
    public async Task A_stalled_prompt_and_a_silent_turn_are_both_reported()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("slow"), default);
        await Prompted("slow");
        (await clock.Pending(CopilotAcpAdapter.StallAfter)).SetResult();
        Assert.Equal<string>(["negotiated", "turn-start", "fault:prompt-stalled"], await Events(3));
        await Quiet(TurnSettle.SilentAfter);
        Assert.Equal(("prompt-stalled", "turn-silent"), (adapter.Fault, await Silent()));
        agent.Update("agent_message_chunk");
        var seen = await Events(7);
        Assert.Equal(["ingested", "recovered", "turn-heard"], seen[^4..].Order().Where(k => k != "fault:turn-silent"));
        Assert.Equal((null, null), (adapter.Fault, await Silent()));
    }

    // A malformed answer with no idle after it proves nothing: the op reconciles, but no idle is made up for it (Q19 P1 on #8461). Its open
    // question stays open and held work stays held, whatever the wait, until the runtime's own idle settles the turn.
    [Fact]
    public async Task A_malformed_answer_with_no_idle_after_it_ends_nothing_until_a_real_idle()
    {
        var prompt = await Silenced();
        AskPermission("7");
        var q = await Asked();
        var held = adapter.SendAsync(Env("second"), default);
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}}}""");
        Assert.Equal("unknown", (await Events(5))[^1]);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.False(clock.Armed(CopilotAcpAdapter.IdleSettleAfter));
        Assert.NotNull(adapter.Question(q));
        Runtime("assistant.idle");
        (await clock.Pending(CopilotAcpAdapter.IdleSettleAfter)).SetResult();
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
    }

    // A real idle read with no turn content yet (while the write completes, before the malformed answer, or after it but before it is
    // handled) is kept, not dropped: once the answer is seen malformed it settles the turn, so held mail never waits for ever (#8461 HWVaw).
    [Theory, InlineData("writing", false), InlineData("before", false), InlineData("after", false), InlineData("after", true)]
    public async Task A_real_idle_with_no_turn_content_settles_the_turn_once_its_answer_is_seen_malformed(string when, bool aborted)
    {
        Clocked();
        await Ready();
        if (when == "writing") { agent.OnPrompt = () => { Runtime("assistant.idle"); agent.Say("""{"jsonrpc":"2.0","method":"_ping"}"""); }; }
        var first = Env("first");
        await adapter.SendAsync(first, default);
        var malformed = $$$"""{"jsonrpc":"2.0","id":{{{(await Prompted("first")).GetProperty("id").GetInt64()}}}}""";
        var held = adapter.SendAsync(Env("second"), default);
        if (when == "before") { Runtime("assistant.idle"); }
        agent.Say(malformed);
        if (when == "after") { Runtime("assistant.idle", aborted ? """{"aborted":true}""" : "{}"); }
        (await clock.Pending(CopilotAcpAdapter.IdleSettleAfter)).SetResult();
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "unknown", "turn-end:" + (aborted ? "cancelled" : "idle-unanswered"), "turn-start"], await Events(5));
        Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(first.Fields.OperationId, default)).State);
    }

    [Fact]
    public async Task A_kept_idle_is_superseded_by_a_later_model_turn()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var malformed = $$$"""{"jsonrpc":"2.0","id":{{{(await Prompted("first")).GetProperty("id").GetInt64()}}}}""";
        Runtime("assistant.idle");
        Runtime("assistant.turn_start", """{"turnId":"1"}""");
        agent.Say(malformed);
        Assert.Equal("unknown", (await Events(3))[^1]);
        Assert.True(await agent.Silent());
        Assert.False(clock.Armed(CopilotAcpAdapter.IdleSettleAfter));
    }

    // #8288 row 1 (N1c): a loaded session's schedules are re-armed by keeper prompts, which go ahead of held mail and behind each other.
    [Fact]
    public async Task Keeper_prompts_go_ahead_of_held_mail_in_their_own_order()
    {
        Assert.Equal("acp:not-negotiated", adapter.Arm("/every 1h report"));
        var prompt = await Working("mine");
        var mail = adapter.SendAsync(Env("mail"), default);
        Assert.Null(adapter.Arm("/every 1h report"));
        Assert.Null(adapter.Arm("/after 5m tidy"));
        Assert.True(await agent.Silent() && !mail.IsCompleted);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        agent.Reply(await Prompted("/every 1h report"), """{"stopReason":"end_turn"}""");
        agent.Reply(await Prompted("/after 5m tidy"), """{"stopReason":"end_turn"}""");
        await Prompted("mail");
        Assert.Equal(Outcome.Admitted, (await mail.WaitAsync(HangGuard)).Outcome);
    }
    // #9337 (r5013162729): nothing is steered while a keeper prompt is held (it would get ahead of the re-arm) or running (it would land in it).
    [Fact]
    public async Task Nothing_is_steered_while_a_keeper_prompt_is_held_or_running()
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        Assert.Null(adapter.Arm("/every 1h report"));
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        Assert.True(await agent.Silent() && !urgent.IsCompleted);
        agent.Reply(first, """{"stopReason":"end_turn"}""");
        var keeper = await Prompted("/every 1h report");
        Assert.True(await agent.Silent() && !urgent.IsCompleted);
        agent.Reply(keeper, """{"stopReason":"end_turn"}""");
        await Prompted("now");
        Assert.Equal(Outcome.Admitted, (await urgent.WaitAsync(HangGuard)).Outcome);
    }
    [Fact]
    public async Task A_question_asked_in_a_runtime_turn_is_answerable_in_it_and_closed_when_it_settles()
    {
        await Ready();
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        AskPermission("7");
        var q = await Asked();
        Assert.NotNull(adapter.Question(q));
        Runtime("assistant.idle", """{"aborted":true}""");
        var closed = await agent.Next();
        Assert.Equal((7, "cancelled"), (closed.GetProperty("id").GetInt32(), closed.GetProperty("result").GetProperty("outcome").GetProperty("outcome").GetString()));
        Assert.Equal<string>(["negotiated", "turn-start", "question", "question-closed", "turn-end:aborted"], await Events(5));
        Assert.Equal(Outcome.Stale, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);

        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        AskPermission("8");
        var second = (await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "question").Skip(1).FirstAsync().AsTask().WaitAsync(HangGuard));
        Assert.Equal("acp-run-2", second.TurnId);
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(second.QuestionId!.Value, Answer(second.QuestionId!.Value, "allow_once"), default)).Outcome);
    }

    // #8288 row 9 (N9): background work is what the runtime still runs after its loop went idle (assistant.idle) until the session is idle
    // (session.idle: no background agents or attached shells in flight, CLI 1.0.129 schema), and each subagent from its start to its end.
    async Task<int> Background(int nth) => await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "background").Skip(nth - 1).FirstAsync()
        .AsTask().WaitAsync(HangGuard) is not null ? adapter.BackgroundWork : -1;
    void Subagent(string type, string call, string agentId = "agent-1") => Runtime(type, $$"""{"toolCallId":"{{call}}","agentName":"explore","agentDisplayName":"Explore","agentDescription":"d","executionMode":"background"}""", agentId: agentId);

    [Fact]
    public async Task Background_work_runs_from_the_loops_idle_until_the_session_is_idle_and_never_holds_a_prompt()
    {
        await Ready();
        Assert.Equal(0, adapter.BackgroundWork);
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        Subagent("subagent.started", "call-1");
        Assert.Equal(1, await Background(1));
        Subagent("subagent.started", "call-2", "agent-2");
        Subagent("subagent.started", "call-2", "agent-2"); // a replay of the same start is the same agent
        Assert.Equal(2, await Background(2));
        Runtime("assistant.idle");
        Assert.Equal(2, adapter.BackgroundWork);
        Subagent("subagent.completed", "call-1");
        Assert.Equal(1, await Background(3));
        Subagent("subagent.failed", "call-2", "agent-2");
        Runtime("session.idle", "{}", session: "sess_2");
        await RuntimeTurn(2); // events are read in order: both above were seen
        Assert.Equal(1, adapter.BackgroundWork); // agents done, but the session is not idle yet: an attached shell may still run
        Assert.Null(adapter.Running);
        await adapter.SendAsync(Env("while-background"), default);
        agent.Reply(await Prompted("while-background"), """{"stopReason":"end_turn"}""");
        Runtime("session.idle");
        Assert.Equal(0, await Background(4));
        Assert.All(await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "background").Take(4).ToListAsync().AsTask().WaitAsync(HangGuard),
            e => Assert.True(e.TurnId is null && e.OperationId is null));
    }

    // #9148: the keeper's end-if-between is decided under the gate that sends prompts. A turn that opened after the host last read the
    // session idle (here a schedule firing) is never cut: the answer is turn-open and the turn runs to its end. Once the session is idle the
    // gate closes, and no later prompt goes.
    [Fact]
    public async Task End_if_between_never_closes_on_an_open_or_starting_turn_and_once_closed_sends_no_prompt()
    {
        var fired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.Scheduled += n => { if (n.Fired) { fired.TrySetResult(); } };
        var prompt = await Working("mine");
        Assert.False(adapter.TryCloseBetweenTurns(out var open));
        Assert.Equal("acp-turn-1", open);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
        Runtime("session.idle");
        Runtime("user.message", """{"content":"report","source":"schedule-1"}""");
        await fired.Task.WaitAsync(HangGuard);
        Assert.False(adapter.TryCloseBetweenTurns(out open)); // the runtime said a turn is coming before it started it
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start" && e.TurnId == "acp-run-1").AsTask().WaitAsync(HangGuard);
        Assert.False(adapter.TryCloseBetweenTurns(out open));
        Assert.Equal("acp-run-1", open);
        Runtime("assistant.idle");
        Assert.Equal("turn-end:idle", (await adapter.SubscribeAsync(0, default).FirstAsync(e => e.TurnId == "acp-run-1" && e.Kind.StartsWith("turn-end:"))
            .AsTask().WaitAsync(HangGuard)).Kind);
        Assert.False(adapter.TryCloseBetweenTurns(out open)); // background work until the session is idle
        Runtime("session.idle");
        await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "background").Skip(1).FirstAsync().AsTask().WaitAsync(HangGuard);
        Assert.True(adapter.TryCloseBetweenTurns(out open));
        Assert.Null(open);
        var after = adapter.SendAsync(Env("after"), default);
        Assert.True(await agent.Silent() && !after.IsCompleted);
        Assert.True(adapter.TryCloseBetweenTurns(out _));
    }

    // #10639: a stuck-turn recovery's end names the turn it judged: closed only while that same turn (id and start) is open, ours or one the
    // runtime started; once it ended, or the runtime started its own since, that is live work and refused.
    [Fact]
    public async Task A_judged_end_closes_only_the_judged_turn_never_one_the_runtime_started_since()
    {
        var prompt = await Working("mine");
        var (turn, since, _) = adapter.Running!.Value;
        Assert.False(adapter.TryCloseBetweenTurns(out var open, (turn, since.AddTicks(1))));
        Assert.Equal("acp-turn-1", open);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:end_turn"], await Events(3));
        Runtime("session.idle");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start" && e.TurnId == "acp-run-1").AsTask().WaitAsync(HangGuard);
        Assert.False(adapter.TryCloseBetweenTurns(out open, (turn, since)));
        Assert.Equal("acp-run-1", open);
        var runtime = adapter.Running!.Value;
        Assert.True(adapter.TryCloseBetweenTurns(out _, (runtime.Turn, runtime.Since)));
    }

    // #10414 r5112425529: a judged end still waits out a steer in flight. Paused in its mark, the steer would be written after the close was
    // accepted (it rechecks only the turn), leaving its outcome unknown; refused, the recovery tries again once the steer has settled.
    [Fact]
    public async Task A_judged_end_is_refused_while_a_steer_is_in_flight()
    {
        await Ready(meta: Steering);
        await adapter.SendAsync(Env("first"), default);
        await Prompted("first");
        var (turn, since, _) = adapter.Running!.Value;
        var (paused, release) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new ManualResetEventSlim());
        adapter.BeforeWrite = _ => { adapter.BeforeWrite = null; paused.SetResult(); release.Wait(HangGuard); return true; };
        var urgent = adapter.SendAsync(Urgent("now", OriginKind.Person), default);
        await paused.Task.WaitAsync(HangGuard);
        Assert.False(adapter.TryCloseBetweenTurns(out _, (turn, since)));
        release.Set();
        agent.Reply(await agent.Next(), """{"outcome":"injected"}""");
        Assert.Equal(Outcome.Admitted, (await urgent.WaitAsync(HangGuard)).Outcome);
        Assert.True(SpinWait.SpinUntil(() => adapter.TryCloseBetweenTurns(out _, (turn, since)), HangGuard));
    }

    // #9796 review: with no session yet, or after the transport is lost, whether a turn runs is unknown, so the keeper never closes.
    [Fact]
    public async Task End_if_between_refuses_before_the_session_is_known_and_after_the_transport_is_lost()
    {
        Assert.False(adapter.TryCloseBetweenTurns(out var open));
        Assert.Null(open);
        await Ready();
        agent.Close();
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "unknown").AsTask().WaitAsync(HangGuard);
        Assert.False(adapter.TryCloseBetweenTurns(out open));
        Assert.Null(open);
    }

    async Task RuntimeTurn(int nth)
    {
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).Where(e => e.Kind == "turn-start").Skip(nth - 1).FirstAsync().AsTask().WaitAsync(HangGuard);
        Runtime("assistant.idle");
        await adapter.SubscribeAsync(0, default).Where(e => e.Kind.StartsWith("turn-end:")).Skip(nth - 1).FirstAsync().AsTask().WaitAsync(HangGuard);
    }

    [Fact]
    public async Task Our_own_prompts_idle_opens_background_work_a_subagents_idle_does_not_and_the_session_idle_clears_what_was_missed()
    {
        var prompt = await Working("mine");
        Runtime("assistant.idle", "{}", agentId: "agent-1");
        Assert.True(await agent.Silent());
        Assert.Equal(0, adapter.BackgroundWork);
        Runtime("assistant.idle");
        Assert.Equal(1, await Background(1));
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Subagent("subagent.started", "call-9");
        Runtime("session.idle"); // the session is idle with nothing in flight, so an end it never sent is not waited on
        Assert.Equal(0, await Background(2));
    }

    [Fact]
    public async Task A_failed_subagent_ends_its_background_work()
    {
        await Ready();
        Subagent("subagent.started", "call-1");
        Assert.Equal(1, await Background(1));
        Subagent("subagent.failed", "call-1");
        Assert.Equal(0, await Background(2));
    }

    [Fact]
    public async Task A_subagent_dropped_at_capacity_keeps_background_work_open_until_the_session_is_idle()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 1);
        await Ready();
        Subagent("subagent.started", "call-A");
        Assert.Equal(1, await Background(1));
        Subagent("subagent.started", "call-B", "agent-2"); // not tracked: the set is full
        Subagent("subagent.completed", "call-A");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard); // events are read in order: both above were seen
        Assert.Equal(1, adapter.BackgroundWork); // B may still run
        Runtime("session.idle");
        Assert.Equal(0, await Background(1)); // the one-event log now holds only this background event
    }

    [Fact]
    public async Task A_replayed_start_of_a_tracked_subagent_at_capacity_is_no_overflow()
    {
        adapter = new(new AcpClient(agent), @"C:\work", capacity: 1);
        await Ready();
        Subagent("subagent.started", "call-A");
        Assert.Equal(1, await Background(1));
        Subagent("subagent.started", "call-A"); // the same call again, with the set full: already tracked, so nothing is dropped
        Subagent("subagent.completed", "call-A");
        Runtime("assistant.turn_start", """{"turnId":"0"}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-start").AsTask().WaitAsync(HangGuard); // events are read in order: all above were seen
        Assert.Equal(0, adapter.BackgroundWork);
    }

    [Fact]
    public async Task A_closed_transport_leaves_no_background_work_behind()
    {
        await Ready();
        Subagent("subagent.started", "call-1");
        Assert.Equal(1, await Background(1));
        agent.Close();
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "unknown").AsTask().WaitAsync(HangGuard);
        Assert.Equal(0, adapter.BackgroundWork);
    }

    // #8493: a turn with no runtime activity for SilentAfter, or SilentHeld with prompts held behind it, faults turn-silent (TurnSettle) in its
    // events; report-only, nothing is ended or sent. Its next activity clears it (turn-heard).
    async Task<JsonElement> Silenced()
    {
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait) { Clock = () => now };
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        agent.Update("agent_message_chunk");
        Assert.Equal("ingested", (await Events(3))[^1]);
        await clock.Pending(TurnSettle.SilentCheck);
        return prompt;
    }
    // One silent check, `by` after the last; then waits for the next to be armed.
    async Task Check(TimeSpan by) { now += by; (await clock.Pending(TurnSettle.SilentCheck)).SetResult(); await clock.Pending(TurnSettle.SilentCheck); }
    // Checks SilentCheck apart until `span` has passed.
    async Task Quiet(TimeSpan span) { for (var left = span; left > TimeSpan.Zero; left -= TurnSettle.SilentCheck) { await Check(left < TurnSettle.SilentCheck ? left : TurnSettle.SilentCheck); } }
    // Silent while the last of turn-silent and turn-heard is turn-silent.
    async Task<string?> Silent()
    {
        var kinds = new List<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        try { await foreach (var e in adapter.SubscribeAsync(0, stop.Token)) { kinds.Add(e.Kind); } } catch (OperationCanceledException) { }
        return kinds.LastOrDefault(k => k is "fault:turn-silent" or "turn-heard") == "fault:turn-silent" ? "turn-silent" : null;
    }

    [Fact]
    public async Task A_silent_turn_faults_turn_silent_and_its_next_activity_clears_it()
    {
        var prompt = await Silenced();
        await Quiet(TurnSettle.SilentAfter - TimeSpan.FromSeconds(1));
        Assert.Null(await Silent()); // nothing held: SilentAfter applies
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", await Silent());
        Assert.Null(adapter.Fault); // the session's prompt faults are another thing
        Assert.Equal("acp-turn-1", adapter.Running?.Turn); // nothing ended
        var held = adapter.SendAsync(Env("second"), default);
        Assert.True(await agent.Silent() && !held.IsCompleted); // nothing sent
        agent.Update("agent_message_chunk");
        Assert.Equal<string>(["negotiated", "turn-start", "ingested", "fault:turn-silent", "turn-heard"], await Events(5));
        Assert.Null(await Silent());
        await Quiet(TurnSettle.SilentHeld - TimeSpan.FromSeconds(1));
        Assert.Null(await Silent());
        await Check(TimeSpan.FromSeconds(1)); // a prompt held: SilentHeld applies
        Assert.Equal("turn-silent", await Silent());
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal<string>(["fault:turn-silent", "turn-heard", "fault:turn-silent", "turn-end:end_turn", "turn-start"], (await Events(8))[^5..]);
    }

    // The turn's end stops its checks: none outlives it.
    [Fact]
    public async Task A_turns_end_stops_its_silent_checks()
    {
        var prompt = await Silenced();
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal("turn-end:end_turn", (await Events(4))[^1]);
        Assert.Equal(0, clock.Open);
    }

    // Silence is summed over the checks, never read off the wall clock: a machine that slept 8 hours, or a clock stepped back, adds at most SilentGap.
    [Fact]
    public async Task A_clock_jump_counts_at_most_one_gap_of_silence()
    {
        await Silenced();
        await Check(TimeSpan.FromHours(8));
        await Check(-TimeSpan.FromHours(1));
        await Check(TimeSpan.FromHours(8));
        Assert.Null(await Silent());
        await Quiet(TurnSettle.SilentAfter - 2 * TurnSettle.SilentGap - TimeSpan.FromSeconds(1));
        Assert.Null(await Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", await Silent());
    }

    // A turn waiting on a person is not silent: no silence accrues while a question bound to it is open.
    [Fact]
    public async Task An_open_question_pauses_the_silent_bound()
    {
        await Silenced();
        var held = adapter.SendAsync(Env("second"), default);
        AskPermission("7");
        var q = await Asked();
        await Quiet(TurnSettle.SilentAfter + TimeSpan.FromMinutes(1));
        Assert.Null(await Silent());
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, "allow_once"), default)).Outcome);
        await Quiet(TurnSettle.SilentHeld - TimeSpan.FromSeconds(1));
        Assert.Null(await Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", await Silent());
        Assert.False(held.IsCompleted);
    }

    [Fact]
    public async Task A_question_opened_after_the_fault_clears_it()
    {
        await Silenced();
        await Quiet(TurnSettle.SilentAfter);
        Assert.Equal(TurnSettle.TurnSilent, adapter.TurnReport?.Fault);
        AskPermission("7");
        await Asked();
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal<(string?, string?)>((null, null), (await Silent(), adapter.TurnReport?.Fault));
    }

    // A long synchronous tool streams nothing while it runs: the turn is not silent until the tool call says completed or failed.
    [Fact]
    public async Task A_running_tool_call_pauses_the_silent_bound()
    {
        await Silenced();
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Build","kind":"execute","status":"in_progress"}}}""");
        Assert.True(await agent.Silent());
        await Quiet(TurnSettle.SilentAfter + TimeSpan.FromMinutes(1));
        Assert.Null(await Silent());
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed"}}}""");
        Assert.True(await agent.Silent());
        await Quiet(TurnSettle.SilentAfter - TimeSpan.FromSeconds(1));
        Assert.Null(await Silent());
        await Check(TimeSpan.FromSeconds(1));
        Assert.Equal("turn-silent", await Silent());
    }

    // A sub-agent's events are our session's activity, though its idle never settles our turn; another session's are not.
    [Fact]
    public async Task A_sub_agents_events_count_as_activity_and_another_sessions_do_not()
    {
        await Silenced();
        await Quiet(TurnSettle.SilentAfter - TimeSpan.FromMinutes(1));
        Runtime("assistant.turn_start", """{"turnId":"0"}""", agentId: "sub-1");
        Runtime("assistant.idle", "{}", agentId: "sub-1");
        Assert.True(await agent.Silent());
        await Quiet(TurnSettle.SilentAfter - TimeSpan.FromMinutes(1));
        Assert.Null(await Silent());
        Assert.Equal("acp-turn-1", adapter.Running?.Turn); // the sub-agent's idle did not end it
        Runtime("assistant.turn_start", """{"turnId":"0"}""", session: "sess_2");
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_2","update":{"sessionUpdate":"agent_message_chunk","content":{"type":"text","text":"ok"}}}}""");
        Assert.True(await agent.Silent());
        await Quiet(TimeSpan.FromMinutes(1));
        Assert.Equal("turn-silent", await Silent());
    }

    // The adapter's backoff and stall waits, each finishing only when a test releases it.
    sealed class Clock
    {
        readonly List<(TimeSpan Delay, TaskCompletionSource Done)> waits = [];
        public Task Wait(TimeSpan delay, CancellationToken ct)
        {
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => done.TrySetCanceled(ct));
            lock (waits) { waits.Add((delay, done)); }
            return done.Task;
        }
        public bool Armed(TimeSpan delay) { lock (waits) { return waits.Any(w => w.Delay == delay && !w.Done.Task.IsCompleted); } }
        public int Open { get { lock (waits) { return waits.Count(w => !w.Done.Task.IsCompleted); } } }
        // The nth open wait of that length, or the latest (a turn's silent check is armed first and shares SteerAnswerWithin's length).
        public async Task<TaskCompletionSource> Pending(TimeSpan delay, int nth = 0, bool latest = false)
        {
            for (var until = DateTime.UtcNow + HangGuard; DateTime.UtcNow < until; await Task.Delay(5))
            {
                lock (waits)
                {
                    var open = waits.Where(w => w.Delay == delay && !w.Done.Task.IsCompleted);
                    if ((latest ? open.LastOrDefault() : open.Skip(nth).FirstOrDefault()) is { Done: { } done }) { return done; }
                }
            }
            throw new TimeoutException($"no {delay} wait");
        }
    }
    readonly Clock clock = new();
    DateTimeOffset now = DateTimeOffset.UnixEpoch;
    void Clocked(bool forms = false) => adapter = new(new AcpClient(agent), @"C:\work", forms: forms, wait: clock.Wait) { Clock = () => now };
    // The CLI's own words for a managed policy it could not apply (1.0.126), never to be logged.
    void Fail(JsonElement prompt, int code = -32603) => agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}},"error":{"code":{{{code}}},"message":"Execution failed: GenericFailure, Managed MCP policy could not be applied"}}""");

    [Fact]
    public async Task An_error_answer_before_any_content_sends_that_prompt_again_after_a_backoff_ahead_of_held_work()
    {
        Clocked();
        await Ready();
        var env = Env("first");
        await adapter.SendAsync(env, default);
        Fail(await Prompted("first"));
        var held = adapter.SendAsync(Env("second"), default);
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State) : default);
        backoff.SetResult();
        var again = await Prompted("first");
        Assert.True(await agent.Silent() && !held.IsCompleted);
        agent.Reply(again, """{"stopReason":"end_turn"}""");
        await Prompted("second");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-start", "turn-end:end_turn", "turn-start"], await Events(6));
        Assert.Equal((Outcome.Evidence, S.Processed, "acp-turn-1"), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var r ? (r.Outcome, r.State, r.NativeId) : default);
        Assert.Null(adapter.Fault);
    }
    // #8305 (Arm): a keeper prompt goes ahead of held mail waiting to go again after an error answer, not behind it.
    [Fact]
    public async Task A_keeper_prompt_goes_ahead_of_a_prompt_backing_off()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        Fail(await Prompted("first"));
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        Assert.Null(adapter.Arm("/every 1h report"));
        backoff.SetResult();
        agent.Reply(await Prompted("/every 1h report"), """{"stopReason":"end_turn"}""");
        agent.Reply(await Prompted("first"), """{"stopReason":"end_turn"}""");
    }
    [Fact]
    public async Task Error_answers_in_a_row_fault_the_session_under_fixed_log_codes_and_a_normal_turn_end_recovers_it()
    {
        Clocked();
        await Ready();
        var log = Channel.CreateUnbounded<string>();
        using var stop = new CancellationTokenSource();
        var logging = AgentBridge.Inbox.Keeper.KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, stop.Token), line => log.Writer.TryWrite(line), stop.Token);
        await adapter.SendAsync(Env("x"), default);
        for (var i = 1; i <= CopilotAcpAdapter.FaultAfter; i++)
        {
            Assert.Null(adapter.Fault);
            Fail(await Prompted("x"));
            (await clock.Pending(TimeSpan.FromSeconds(2 << (i - 1)))).SetResult();
        }
        Assert.Equal("prompt-failed", adapter.Fault);
        var last = await Prompted("x");
        agent.Update("agent_message_chunk");
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-start", "prompt-error", "turn-start", "fault:prompt-failed", "prompt-error",
            "turn-start", "ingested", "recovered"], await Events(11));
        Assert.Null(adapter.Fault);
        agent.Reply(last, """{"stopReason":"end_turn"}""");
        Assert.Equal("turn-end:end_turn", (await Events(12))[^1]);
        var lines = await log.Reader.ReadAllAsync().Take(5).ToListAsync().AsTask().WaitAsync(HangGuard);
        Assert.Equal<string>(["keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)", "keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)",
            "keeper: acp-prompt-failed: prompts keep failing (acp-turn-1)", "keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)", "keeper: acp-recovered (-)"], lines);
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // FABLE-KEEPER-TURN-NEVER-ENDS item 3: the trace keeps the last lines only, each on one line and cut short, and a streamed run as one line.
    [Fact]
    public void An_acp_trace_keeps_only_its_latest_lines_each_cut_short_and_a_repeated_line_once_with_its_count()
    {
        var trace = new AcpTrace(3) { Clock = () => new DateTimeOffset(2026, 1, 2, 3, 4, 5, 678, TimeSpan.Zero) };
        foreach (var line in new[] { "a", "b", "c\r\nd", "c\r\nd", new string('e', 300) }) { trace.Add(line); }
        var kept = trace.Since(0);
        Assert.Equal<string>(["03:04:05.678 b", "03:04:05.678 c  d (x2)", "03:04:05.678 " + new string('e', AcpTrace.Width)], [.. kept.Select(l => l.Line)]);
        Assert.Empty(trace.Since(kept[^1].Seq));
        trace.Add("f");
        Assert.Equal<string>(["03:04:05.678 f"], [.. trace.Since(kept[^1].Seq).Select(l => l.Line)]);
    }
    async Task<(Channel<string> Log, CancellationTokenSource Stop, Task Logging)> Traced(AcpTrace trace, bool clocked = false)
    {
        adapter = clocked ? new(new AcpClient(agent) { Trace = trace }, @"C:\work", wait: clock.Wait) : new(new AcpClient(agent) { Trace = trace }, @"C:\work");
        await Ready();
        var (log, stop) = (Channel.CreateUnbounded<string>(), new CancellationTokenSource());
        return (log, stop, AgentBridge.Inbox.Keeper.KeeperServe.LogFaultsAsync(adapter.SubscribeAsync(0, stop.Token), line => log.Writer.TryWrite(line), stop.Token, trace.Since));
    }
    static async Task<List<string>> Logged(Channel<string> log, int count) =>
        [.. (await log.Reader.ReadAllAsync().Take(count).ToListAsync().AsTask().WaitAsync(HangGuard)).Select(l => l.StartsWith("keeper: acp-trace: ") ? "trace: " + l[(19 + 13)..] : l)];
    // An error answer is logged with the frames that led to it, by shape only: the prompt's text and the agent's error words stay out.
    [Fact]
    public async Task An_error_answer_is_logged_with_the_acp_frames_before_it_by_shape_never_their_text()
    {
        var (log, stop, logging) = await Traced(new AcpTrace(), clocked: true);
        await adapter.SendAsync(Env("secret words"), default);
        var prompt = await Prompted("secret words");
        agent.Say("a banner, not a message");
        Fail(prompt);
        Assert.Equal<string>(["keeper: acp-prompt-error: the prompt goes again after a backoff (acp-turn-1)", "trace: out: initialize id 0", "trace: in: result id 0",
            "trace: out: session/new id 1", "trace: in: result id 1", "trace: out: session/prompt id 2", "trace: in: not a message (23 chars)", "trace: in: error id 2 code -32603"],
            await Logged(log, 8));
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // Q8's read of #8549: what the agent names (a method, a request id, an update kind, an event type, a stop reason) is shown only when it
    // is a value this client knows; anything else, even a short identifier, is a fixed marker, so an agent-chosen word never reaches the log.
    [Fact]
    public async Task An_agent_chosen_name_never_reaches_the_trace_only_known_labels_do()
    {
        var (log, stop, logging) = await Traced(new AcpTrace(), clocked: true);
        await adapter.SendAsync(Env("first"), default);
        var first = await Prompted("first");
        agent.Say("""{"jsonrpc":"2.0","method":"hunter2","params":{"type":"hunter2","update":{"sessionUpdate":"hunter2"}}}""");
        agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","type":"hunter2"}}""");
        agent.Update("hunter2");
        agent.Say("""{"jsonrpc":"2.0","id":"hunter2","method":"hunter2","params":{}}""");
        agent.Reply(first, """{"stopReason":"hunter2"}""");
        await adapter.SendAsync(Env("second"), default);
        Fail(await Prompted("second"));
        var lines = new List<string>();
        while (lines.LastOrDefault()?.Contains("in: error id") != true) { lines.Add(await log.Reader.ReadAsync().AsTask().WaitAsync(HangGuard)); }
        Assert.DoesNotContain(lines, l => l.Contains("hunter2"));
        Assert.Contains(lines, l => l.EndsWith("in: other other"));
        Assert.Contains(lines, l => l.Contains("in: session/update other"));
        Assert.Contains(lines, l => l.EndsWith("in: other id string(7)"));
        Assert.Contains(lines, l => l.EndsWith("stopReason other"));
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // An answer that cannot be read, and then the transport closing, are each logged under a fixed code with only the trace since the last dump.
    [Fact]
    public async Task An_unreadable_answer_and_a_closed_transport_are_logged_with_only_the_trace_since_the_last_dump()
    {
        var (log, stop, logging) = await Traced(new AcpTrace());
        await adapter.SendAsync(Env("working"), default);
        var prompt = await Prompted("working");
        agent.Update("agent_message_chunk");
        agent.Update("agent_message_chunk");
        agent.Update("my token is hunter2");
        agent.Reply(prompt, "{}");
        Assert.Equal<string>(["keeper: acp-prompt-unknown: no readable answer (malformed, or the transport closed) (acp-turn-1)", "trace: out: initialize id 0",
            "trace: in: result id 0", "trace: out: session/new id 1", "trace: in: result id 1", "trace: out: session/prompt id 2",
            "trace: in: session/update agent_message_chunk (x2)", "trace: in: session/update other", "trace: in: result id 2"], await Logged(log, 9));
        agent.Close();
        var closed = await Logged(log, 2);
        Assert.StartsWith("keeper: acp-prompt-unknown: ", closed[0]);
        Assert.Equal("trace: closed with 0 pending", closed[1]);
        stop.Cancel();
        await logging.WaitAsync(HangGuard);
    }
    // An error once the turn began settles it (the agent may have acted, so it is never sent again), as does one for a request the agent
    // could not take; the next prompt goes at once.
    [Theory]
    [InlineData(-32603, true)]
    [InlineData(-32602, false)]
    public async Task An_error_answer_that_cannot_be_retried_ends_that_turn_and_the_next_prompt_goes(int code, bool content)
    {
        Clocked();
        await Ready();
        var env = Env("working");
        await adapter.SendAsync(env, default);
        var prompt = await Prompted("working");
        if (content) { agent.Update("agent_message_chunk"); }
        var held = adapter.SendAsync(Env("next"), default);
        Assert.True(await agent.Silent());
        Fail(prompt, code);
        await Prompted("next");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", .. content ? ["ingested"] : Array.Empty<string>(), "turn-end:error", "turn-start"], await Events(content ? 5 : 4));
        Assert.Equal((Outcome.Evidence, content ? S.RuntimeIngested : S.ProviderAdmitted, Receipt.TurnSettled),
            await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State, q.Reason) : default);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-error"), await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, "acp-turn-1", 0, CancelScope.Session, default) is var c ? (c.Outcome, c.Reason) : default);
    }
    [Fact]
    public async Task A_prompt_with_no_content_past_the_stall_limit_faults_the_session_without_cancelling_and_its_content_recovers_it()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("slow"), default);
        var prompt = await Prompted("slow");
        (await clock.Pending(CopilotAcpAdapter.StallAfter)).SetResult();
        Assert.Equal<string>(["negotiated", "turn-start", "fault:prompt-stalled"], await Events(3));
        Assert.Equal("prompt-stalled", adapter.Fault);
        Assert.True(await agent.Silent());
        agent.Update("agent_message_chunk");
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "fault:prompt-stalled", "ingested", "recovered", "turn-end:end_turn"], await Events(6));
        Assert.Null(adapter.Fault);
    }
    [Fact]
    public async Task Transport_close_while_a_prompt_waits_to_go_again_leaves_it_reconciling_never_refused()
    {
        Clocked();
        await Ready();
        var env = Env("first");
        await adapter.SendAsync(env, default);
        Fail(await Prompted("first"));
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        agent.Close();
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "unknown"], await Events(4));
        Assert.Equal((Outcome.Unknown, "reconciling"), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.Reason) : default);
        backoff.SetResult();
        Assert.True(await agent.Silent());
    }
    // A cancel names the turn its caller was given, which a prompt going again keeps: while it waits it is withdrawn, never sent again.
    [Fact]
    public async Task Cancel_while_a_prompt_waits_to_go_again_withdraws_it_and_held_work_goes_on()
    {
        Clocked();
        await Ready();
        var env = Env("first");
        var turn = (await adapter.SendAsync(env, default)).NativeId!;
        Fail(await Prompted("first"));
        var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
        var held = adapter.SendAsync(Env("second"), default);
        var c = await adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-error"), (c.Outcome, c.Reason));
        await Prompted("second"); // without waiting out the withdrawn prompt's backoff
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-end:error", "turn-start"], await Events(5));
        Assert.Equal((Outcome.Evidence, S.ProviderAdmitted, turn), await adapter.QueryOutcomeAsync(env.Fields.OperationId, default) is var q ? (q.Outcome, q.State, q.NativeId) : default);
        backoff.SetResult();
        Assert.True(await agent.Silent());
    }
    // A response the client could not decode is not a stall: nothing more can show progress for it, so it is never faulted as one.
    [Fact]
    public async Task An_undecodable_response_cancels_the_stall_watch()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        var stall = await clock.Pending(CopilotAcpAdapter.StallAfter);
        agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}}}""");
        Assert.Equal("unknown", (await Events(3))[^1]);
        Assert.True(stall.Task.IsCanceled);
    }
    // While it is being written again it can be neither withdrawn nor yet cancelled; a cancel then is unknown and not kept, so the next reaches it.
    [Fact]
    public async Task Cancel_while_a_prompt_is_written_again_is_unknown_and_a_later_cancel_reaches_it()
    {
        Clocked();
        await Ready();
        var turn = (await adapter.SendAsync(Env("first"), default)).NativeId!;
        Fail(await Prompted("first"));
        Task<AdapterResult>? during = null;
        agent.OnPrompt = () => during = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        (await clock.Pending(TimeSpan.FromSeconds(2))).SetResult();
        var again = await Prompted("first");
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-resending"), await during!.WaitAsync(HangGuard) is var d ? (d.Outcome, d.Reason) : default);
        // The written line reaches the agent before the adapter marks it sent; its turn-start shows the write is over (#9477).
        Assert.Equal<string>(["negotiated", "turn-start", "prompt-error", "turn-start"], await Events(4));
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        Assert.Equal("session/cancel", (await agent.Next()).GetProperty("method").GetString());
        agent.Reply(again, """{"stopReason":"cancelled"}""");
        Assert.Equal(Outcome.CancelUnknown, (await cancel.WaitAsync(HangGuard)).Outcome);
    }
    // A permission request, even with no turn content before it, shows the prompt running: a tool a person allowed may have run, so an
    // error answering that prompt ends it and never sends it again (nor does waiting on a person count as a stall). So does an ask_user form.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_prompt_that_asked_a_question_is_never_sent_again_after_an_error(bool form)
    {
        Clocked(form);
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        var stall = await clock.Pending(CopilotAcpAdapter.StallAfter);
        if (form) { AskForm(); } else { AskPermission(); }
        var q = await Asked();
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(q, Answer(q, form ? """{"drink":"tea"}""" : "allow_once"), default)).Outcome);
        var answered = (await agent.Next()).GetProperty("result");
        Assert.Equal(form ? "accept" : "allow_once", form ? answered.GetProperty("action").GetString() : answered.GetProperty("outcome").GetProperty("optionId").GetString());
        stall.SetResult();
        Fail(prompt);
        Assert.Equal("turn-end:error", (await Events(5))[^1]);
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
    }
    // #8303 HIAAC: a schedule the prompt made shows it ran, so an error answering it never sends it again (that would make the schedule twice).
    [Fact]
    public async Task A_prompt_that_made_a_schedule_is_never_sent_again_after_an_error()
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("/every 1h report"), default);
        var prompt = await Prompted("/every 1h report");
        Runtime("session.schedule_created", """{"id":1,"intervalMs":3600000,"prompt":"report","recurring":true}""");
        Fail(prompt);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:error"], await Events(3));
        await adapter.SendAsync(Env("second"), default);
        await Prompted("second");
    }
    // An error answering a prompt being cancelled (it may come instead of "cancelled") ends it: the cancel is not undone by sending it again.
    [Fact]
    public async Task A_cancelled_prompt_answered_with_an_error_is_not_sent_again()
    {
        Clocked();
        await Ready();
        var turn = (await adapter.SendAsync(Env("first"), default)).NativeId!;
        var prompt = await Prompted("first");
        var cancel = adapter.CancelAsync(Guid.NewGuid(), adapter.RuntimeEpoch, turn, 0, CancelScope.Session, default);
        Assert.Equal("session/cancel", (await agent.Next()).GetProperty("method").GetString());
        Fail(prompt);
        Assert.Equal((Outcome.CancelUnknown, "outcome-unknown:prompt-error"), await cancel.WaitAsync(HangGuard) is var c ? (c.Outcome, c.Reason) : default);
        Assert.Equal<string>(["negotiated", "turn-start", "turn-end:error"], await Events(3));
        Assert.True(await agent.Silent());
    }
    // Only an error the agent sent is its answer; a response this client could not decode stays unknown and blocks the session, as before.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_agent_error_ends_the_turn_but_an_undecodable_response_stays_unknown(bool sent)
    {
        Clocked();
        await Ready();
        await adapter.SendAsync(Env("first"), default);
        var prompt = await Prompted("first");
        agent.Update("agent_message_chunk");
        var held = adapter.SendAsync(Env("second"), default);
        if (sent) { Fail(prompt); } else { agent.Say($$$"""{"jsonrpc":"2.0","id":{{{prompt.GetProperty("id").GetInt64()}}}}"""); }
        Assert.Equal(sent ? "turn-end:error" : "unknown", (await Events(4))[^1]);
        if (sent) { await Prompted("second"); } else { Assert.True(await agent.Silent() && !held.IsCompleted); }
    }

    // #8288 row 2 (N2): the slash commands the runtime lists (ACP available_commands_update) are the session's commands[], each update
    // replacing the last. A message whose first token is one goes out as its own session/prompt once the session is idle, never by steering.
    void Commands(string names, string session = "sess_1") => agent.Say(
        $$$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{{session}}}}","update":{"sessionUpdate":"available_commands_update","availableCommands":[{{{{names}}}}]}}}""");
    Task Published(int count) => adapter.SubscribeAsync(0, default).Where(e => e.Kind == "commands").Skip(count - 1).FirstAsync().AsTask().WaitAsync(HangGuard);

    [Fact]
    public async Task The_runtimes_slash_commands_are_published_and_replaced_by_each_update()
    {
        await Ready();
        Assert.Empty(adapter.Commands);
        Commands("""{"name":"model","description":"Pick a model","input":{"hint":"model id"}},{"name":"compact","description":"Compact"}""");
        await Published(1);
        Assert.Equal<string>(["model", "compact"], adapter.Commands);
        Commands("""{"name":"other"}""", session: "sess_2"); // another session's list is not this one's
        Commands("""{"name":"help","description":"Help"},{"description":"no name"}""");
        await Published(2);
        Assert.Equal<string>(["help"], adapter.Commands);
        Assert.True(adapter.IsCommand("/help me") && adapter.IsCommand("  /help") && !adapter.IsCommand("/model") && !adapter.IsCommand("help") && !adapter.IsCommand("/helps"));
        Assert.Null(adapter.Running); // a commands update is not turn content
    }

    // #8425: the runtime may list a new session's commands before session/new answers, so before its id is known. They are that session's.
    [Fact]
    public async Task Slash_commands_listed_before_session_new_answers_are_the_new_sessions()
    {
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{}}""");
        var session = await agent.Next();
        Commands("""{"name":"compact"}""");
        Commands("""{"name":"other"}""", session: "sess_2"); // another session's list is not this one's
        agent.Reply(session, """{"sessionId":"sess_1"}""");
        await negotiate.WaitAsync(HangGuard);
        Assert.Equal<string>(["compact"], adapter.Commands);
        Assert.True(adapter.IsCommand("/compact"));
    }

    [Fact]
    public async Task A_listed_slash_command_goes_as_a_session_prompt_when_the_session_is_idle()
    {
        await Ready();
        Commands("""{"name":"compact"}""");
        await Published(1);
        var sent = adapter.SendAsync(Env("/compact"), default);
        var prompt = await Prompted("/compact");
        Assert.Equal(Outcome.Admitted, (await sent.WaitAsync(HangGuard)).Outcome);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "commands", "turn-start", "turn-end:end_turn"], await Events(4));
    }

    [Fact]
    public async Task A_listed_slash_command_during_a_turn_is_never_steered_and_goes_once_the_turn_ends()
    {
        var prompt = await Working("first");
        Commands("""{"name":"compact"}""");
        await Published(1);
        Assert.Equal((Outcome.Unsupported, "acp:command-next-turn"), await adapter.SteerAsync(Env("/compact", cls: MessageClass.Urgent), default) is var s ? (s.Outcome, s.Reason) : default);
        Assert.Equal((Outcome.Unsupported, Capabilities.Unsupported(Cap.Steer)), await adapter.SteerAsync(Env("/nope"), default) is var n ? (n.Outcome, n.Reason) : default);
        var held = adapter.SendAsync(Env("/compact", cls: MessageClass.Urgent), default);
        Assert.True(await agent.Silent() && !held.IsCompleted);
        Assert.Equal((1, 0), adapter.TurnReport is { } t ? (t.Held, t.Urgent) : default); // never counted as urgent mail a steer could take
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        await Prompted("/compact");
        Assert.Equal(Outcome.Admitted, (await held.WaitAsync(HangGuard)).Outcome);
    }

    // #8288 row 10 (N10a, #9758): the session's usage{used,size,lastCall}. used and size come from ACP usage_update (the context window),
    // lastCall from the latest assistant.usage. Notifications are read in order, so a commands update after them says they were read.
    void UsageUpdate(string fields, string session = "sess_1") => agent.Say(
        $$$$"""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"{{{{session}}}}","update":{"sessionUpdate":"usage_update",{{{{fields}}}}}}}""");
    int synced;
    async Task Synced() { Commands($$"""{"name":"s{{++synced}}"}"""); await Published(synced); }

    [Fact]
    public async Task Usage_is_unknown_until_the_runtime_reports_it_and_each_update_replaces_the_last()
    {
        await Ready();
        await Synced();
        Assert.Null(adapter.Usage); // never reported: unknown, not 0
        UsageUpdate("\"used\":1200,\"size\":200000");
        await Synced();
        Assert.Equal(new AcpUsage(1200, 200000, null), adapter.Usage);
        UsageUpdate("\"used\":0,\"size\":128000,\"cost\":{\"amount\":0.5,\"currency\":\"USD\"}");
        UsageUpdate("\"used\":5,\"size\":9", session: "sess_2"); // another session's usage is not this one's
        await Synced();
        Assert.Equal(new AcpUsage(0, 128000, null), adapter.Usage);
        Assert.Null(adapter.Running); // a usage update is not turn content
    }

    [Fact]
    public async Task Usage_during_a_turn_is_kept_and_is_not_turn_content()
    {
        var prompt = await Working("first");
        UsageUpdate("\"used\":4000,\"size\":200000");
        await Synced();
        Assert.Equal(new AcpUsage(4000, 200000, null), adapter.Usage);
        agent.Reply(prompt, """{"stopReason":"end_turn"}""");
        Assert.Equal<string>(["negotiated", "turn-start", "commands", "turn-end:end_turn"], await Events(4)); // never "ingested"
    }

    [Fact]
    public async Task The_last_call_is_the_latest_assistant_usage_a_subagents_too()
    {
        await Ready();
        Runtime("assistant.usage", """{"model":"claude-opus-5.5","inputTokens":900,"outputTokens":40,"cacheReadTokens":800,"cost":1}""");
        await Synced();
        Assert.Equal((null, null, new AcpCall("claude-opus-5.5", 900, 40, 800, null)), (adapter.Usage?.Used, adapter.Usage?.Size, adapter.Usage?.LastCall));
        UsageUpdate("\"used\":1200,\"size\":200000");
        Runtime("assistant.usage", """{"model":"gpt-6-sol","inputTokens":10,"outputTokens":2}""", agentId: "agent-1");
        Runtime("assistant.usage", """{"model":"other","inputTokens":1,"outputTokens":1}""", session: "sess_2");
        await Synced();
        Assert.Equal((1200L, 200000L, new AcpCall("gpt-6-sol", 10, 2, null, null)), (adapter.Usage?.Used, adapter.Usage?.Size, adapter.Usage?.LastCall));
    }

    // #9758 N10c: the total sums every assistant.usage of this session since the adapter's first one (since-start, never carried over): a part
    // no call reported stays unknown, never 0; another session's and a malformed one are not counted.
    [Fact]
    public async Task The_total_sums_every_call_of_this_session_since_its_first()
    {
        var at = new DateTimeOffset(2026, 12, 24, 9, 0, 0, TimeSpan.Zero);
        var now = at;
        adapter = new(new AcpClient(agent), @"C:\work") { Clock = () => now };
        await Ready();
        Runtime("assistant.usage", """{"model":"a","inputTokens":900,"outputTokens":40}""");
        await Synced();
        Assert.Equal(new AcpTotal(1, 900, 40, null, null, at), adapter.Usage?.Total);
        now = at.AddMinutes(5);
        Runtime("assistant.usage", """{"model":"b","inputTokens":10,"outputTokens":2,"cacheReadTokens":800}""", agentId: "agent-1");
        Runtime("assistant.usage", """{"model":"c","inputTokens":1,"outputTokens":1}""", session: "sess_2");
        Runtime("assistant.usage", """{"model":"d","inputTokens":-3}""");
        await Synced();
        Assert.Equal(new AcpTotal(2, 910, 42, 800, null, at), adapter.Usage?.Total);
        Assert.Equal(new AcpCall("b", 10, 2, 800, null), adapter.Usage?.LastCall);
    }

    [Theory]
    [InlineData("\"used\":\"1200\",\"size\":200000")]
    [InlineData("\"used\":-1,\"size\":200000")]
    [InlineData("\"used\":300000,\"size\":200000")]
    [InlineData("\"used\":10,\"size\":0")]
    [InlineData("\"size\":200000")]
    [InlineData("\"used\":1.5,\"size\":200000")]
    public async Task A_malformed_usage_update_is_dropped_and_logged_once(string fields)
    {
        var logged = new List<string>();
        adapter = new(new AcpClient(agent), @"C:\work") { Log = logged.Add };
        await Ready();
        UsageUpdate("\"used\":1200,\"size\":200000");
        UsageUpdate(fields);
        UsageUpdate(fields);
        Runtime("assistant.usage", """{"model":"m","inputTokens":-3}""");
        await Synced();
        Assert.Equal(new AcpUsage(1200, 200000, null), adapter.Usage);
        Assert.Equal(["acp:usage-malformed"], logged.Where(l => !l.StartsWith("acp: the runtime did not confirm the read-only", StringComparison.Ordinal))); // #9730 N7a's note is its own test's
    }

    // A caller's long-lived token (a host-lifetime one, say) must not keep an adapter alive: its withdrawal is released once the send leaves the FIFO.
    [MethodImpl(MethodImplOptions.NoInlining)]
    static async Task<WeakReference> SendAndFinish(CancellationToken longLived)
    {
        var agent = new FakeAgent();
        var adapter = new CopilotAcpAdapter(new AcpClient(agent), @"C:\work");
        var negotiate = adapter.NegotiateAsync(default);
        agent.Reply(await agent.Next(), """{"protocolVersion":1,"agentCapabilities":{},"authMethods":[]}""");
        agent.Reply(await agent.Next(), """{"sessionId":"sess_1"}""");
        await negotiate;
        var admitted = adapter.SendAsync(Env("hello"), longLived);
        agent.Reply(await agent.Next(), """{"stopReason":"end_turn"}""");
        await admitted.WaitAsync(HangGuard);
        agent.Close();
        return new WeakReference(adapter);
    }

    [Fact]
    public async Task A_sent_operation_releases_its_callers_token()
    {
        using var longLived = new CancellationTokenSource();
        var adapter = await SendAndFinish(longLived.Token);
        for (var i = 0; i < 50 && adapter.IsAlive; i++) { await Task.Delay(20); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); }
        Assert.False(adapter.IsAlive);
        GC.KeepAlive(longLived);
    }

    // #8288 row 16 (N16a): a headless session's turns, kept by its keeper and served as session.history.
    void Said(string update) => agent.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":""" + update + "}}");
    void Chunk(string kind, string text) => Said($$$"""{"sessionUpdate":"{{{kind}}}","content":{"type":"text","text":"{{{text}}}"}}""");
    static string Folder() => Path.Combine(AppContext.BaseDirectory, "transcripts-" + Guid.NewGuid().ToString("N"));
    static async Task<IReadOnlyList<AgentBridge.Protocol.HistoryTurn>> Kept(string folder, int count, bool running = false)
    {
        for (var waited = TimeSpan.Zero; waited < HangGuard; waited += TimeSpan.FromMilliseconds(20))
        {
            if (KeeperTranscript.Read(folder, "sess_1", null, 50).Turns is { } turns && turns.Count == count && (turns[^1].Running == true) == running) { return turns; }
            await Task.Delay(20);
        }
        throw new TimeoutException();
    }

    [Fact]
    public async Task A_headless_turn_is_kept_for_history_when_it_ends_with_its_tool_call_and_updates_as_one_part()
    {
        var folder = Folder();
        adapter = new(new AcpClient(agent), @"C:\work") { Transcript = new(folder) };
        try
        {
            var prompt = await Working("mine");
            Chunk("agent_thought_chunk", "think");
            Chunk("agent_message_chunk", "hel");
            Chunk("agent_message_chunk", "lo");
            Said("""{"sessionUpdate":"tool_call","toolCallId":"t1","title":"Read file","kind":"read","status":"pending"}""");
            Said("""{"sessionUpdate":"tool_call_update","toolCallId":"t1","status":"completed"}""");
            var live = Assert.Single(await Kept(folder, 1, running: true)); // served while it runs, marked so
            Assert.Equal("mine", live.Prompt!.Text);
            agent.Reply(prompt, """{"stopReason":"end_turn"}""");
            var mine = Assert.Single(await Kept(folder, 1));
            Assert.Equal(live.Id, mine.Id);
            Assert.Equal((AgentBridge.Protocol.TurnKind.User, "mine"), (mine.Kind!.Value, mine.Prompt!.Text));
            Assert.Equal<string>(["Reasoning:think", "Response:hello", "Tool:t1"], mine.Parts.Select(p => $"{p.Kind}:{p.Text ?? p.Id}"));
            Assert.Equal(("read", AgentBridge.Protocol.ToolStatus.Done), (mine.Parts[2].Tool!.Name, mine.Parts[2].Tool!.Status));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

            // A runtime turn's prompt comes only as its user.message, before its turn_start (#9600 review).
            Runtime("user.message", """{"content":"every 5m"}""");
            Runtime("assistant.turn_start", """{"turnId":"0"}""");
            Chunk("agent_message_chunk", "tick");
            Runtime("assistant.idle");
            var both = await Kept(folder, 2);
            Assert.Equal((AgentBridge.Protocol.TurnKind.Scheduled, "every 5m", "tick"), (both[1].Kind!.Value, both[1].Prompt!.Text, both[1].Parts[0].Text));
            // Paged newest first by a turn-id cursor; the oldest page says where the session starts; a cursor no longer kept is stale.
            var newest = KeeperTranscript.Read(folder, "sess_1", null, 1);
            Assert.Equal((both[1].Id, both[1].Id), (newest.Turns![0].Id, newest.Before));
            var oldest = KeeperTranscript.Read(folder, "sess_1", newest.Before, 1);
            Assert.Equal((mine.Id, (string?)null, mine.At), (oldest.Turns![0].Id, oldest.Before, oldest.Start!.At));
            Assert.True(KeeperTranscript.Read(folder, "sess_1", "gone", 1).Stale == true);
        }
        finally { Directory.Delete(folder, true); }
    }

    // #9600 review: a prompt the keeper will not mark never begins a turn, and one that errors to go again is kept once, when it ends.
    [Fact]
    public async Task An_unmarked_prompt_begins_no_turn_and_a_retried_one_is_kept_once()
    {
        var folder = Folder();
        adapter = new(new AcpClient(agent), @"C:\work", wait: clock.Wait) { Transcript = new(folder) };
        try
        {
            await Ready();
            adapter.BeforeWrite = _ => false;
            Assert.Equal(Outcome.Refused, (await adapter.SendAsync(Env("never"), default).WaitAsync(HangGuard)).Outcome);
            Assert.False(adapter.Transcript!.Running);
            adapter.BeforeWrite = null;
            await adapter.SendAsync(Env("first"), default);
            Fail(await Prompted("first"));
            var backoff = await clock.Pending(TimeSpan.FromSeconds(2));
            Assert.False(adapter.Transcript.Running);
            Assert.Empty(KeeperTranscript.Read(folder, "sess_1", null, 50).Turns ?? []);
            backoff.SetResult();
            agent.Reply(await Prompted("first"), """{"stopReason":"end_turn"}""");
            Assert.Equal("first", Assert.Single(await Kept(folder, 1)).Prompt!.Text);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // A load with commands but no conversation keeps no turn: a commands update is no history (#9600 review).
    [Fact]
    public async Task A_commands_only_load_keeps_no_turn()
    {
        var folder = Folder();
        try
        {
            var fake = new FakeAgent();
            var resumed = new CopilotAcpAdapter(new AcpClient(fake), @"C:\work", resume: "sess_1") { Transcript = new(folder) };
            var negotiate = resumed.NegotiateAsync(default);
            fake.Reply(await fake.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
            var id = (await fake.Next()).GetProperty("id").GetInt64();
            fake.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"available_commands_update","availableCommands":[]}}}""");
            fake.Say($$"""{"jsonrpc":"2.0","id":{{id}},"result":null}""");
            await negotiate;
            Assert.Empty(KeeperTranscript.Read(folder, "sess_1", null, 10).Turns ?? []);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A load's replay rebuilds the transcript (never appended to what was kept), its ids stable; a failed load keeps what was.
    [Fact]
    public async Task A_resumed_sessions_replay_replaces_its_transcript_and_a_failed_load_keeps_it()
    {
        var folder = Folder();
        try
        {
            string[] ids = [];
            string? cursor = null;
            foreach (var how in new[] { "loaded", "loaded", "failed" })
            {
                var fake = new FakeAgent();
                var resumed = new CopilotAcpAdapter(new AcpClient(fake), @"C:\work", resume: "sess_1") { Transcript = new(folder) };
                var negotiate = resumed.NegotiateAsync(default);
                fake.Reply(await fake.Next(), """{"protocolVersion":1,"agentCapabilities":{"loadSession":true}}""");
                var id = (await fake.Next()).GetProperty("id").GetInt64();
                foreach (var (kind, text) in new[] { ("user_message_chunk", "a"), ("user_message_chunk", "b"), ("agent_message_chunk", "c"), ("user_message_chunk", "d"), ("agent_thought_chunk", "e") })
                {
                    fake.Say("""{"jsonrpc":"2.0","method":"session/update","params":{"sessionId":"sess_1","update":{"sessionUpdate":"KIND","content":{"type":"text","text":"TEXT"}}}}""".Replace("KIND", kind).Replace("TEXT", text));
                }
                fake.Say(how == "loaded" ? $$"""{"jsonrpc":"2.0","id":{{id}},"result":null}""" : $$$"""{"jsonrpc":"2.0","id":{{{id}}},"error":{"code":-32002,"message":"not found"}}""");
                await negotiate;
                var turns = await Kept(folder, 2);
                Assert.Equal<string>(["ab:c", "d:e"], turns.Select(t => t.Prompt!.Text + ":" + t.Parts[0].Text));
                Assert.Equal(ids.Length > 0, ids.SequenceEqual(turns.Select(t => t.Id))); // stable across a rebuild
                ids = [.. turns.Select(t => t.Id)];
                Assert.Equal("ab", KeeperTranscript.Read(folder, "sess_1", cursor ?? ids[1], 1).Turns![0].Prompt!.Text);
                cursor = KeeperTranscript.Read(folder, "sess_1", null, 1).Before;
                using var quiet = new CancellationTokenSource(200);
                var events = new List<string>();
                try { await foreach (var e in resumed.SubscribeAsync(0, quiet.Token)) { events.Add(e.Kind); } } catch (OperationCanceledException) { }
                Assert.Equal(how == "loaded" ? ["negotiated"] : [], events); // the replay was never turn evidence; a failed load reports no runtime
                Assert.Null(resumed.Running);
            }
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData("system", TurnKind.Notification, UserMessageFrom.Notification)]
    [InlineData("agent-1234", TurnKind.User, UserMessageFrom.Agent)]
    [InlineData("user", TurnKind.User, null)]
    [InlineData("schedule-daily", TurnKind.Scheduled, null)]
    [InlineData(null, TurnKind.Scheduled, null)]
    [InlineData("webhook", TurnKind.User, UserMessageFrom.Other)]
    public void A_runtime_turn_is_attributed_by_its_source(string? source, TurnKind kind, UserMessageFrom? from)
    {
        Assert.Equal((kind, from), CopilotAcpAdapter.RuntimeSender(source));
    }
}
