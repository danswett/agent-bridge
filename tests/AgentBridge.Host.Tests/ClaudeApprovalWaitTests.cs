using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Host.Tests;

// #1003 PR B (docs/design/claude-approval-channel.md): approval.wait. The hook sends the raw PermissionRequest event; the host reads it, builds the shown text and
// waits on the in-memory broker for the person's verdict. Off unless the host is handed the op; real pipe, fake clock.
[Trait("Category", "Network")]
public sealed class ClaudeApprovalWaitTests : IAsyncLifetime
{
    const string Session = "88888888-8888-4888-8888-888888888888";
    const string Person = "person:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Op = "approval.wait";
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(15); // an op that should answer at once but waits fails here instead of hanging
    readonly string root = Path.Combine(Path.GetTempPath(), "abaw-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider clock = new();
    readonly List<string> logs = [];
    readonly Fixture fixture = new();
    readonly Callers callers = new() { Kind = CallerKind.Agent };
    readonly ClaudeApprovalBroker broker;
    readonly ClaudeApprovalQuestions questions;
    readonly List<LocalServer> servers = [];
    AgentCredentials store = null!;
    SessionSource source = null!;
    SessionService sessions = null!;
    static DateTimeOffset Started { get { using var p = Process.GetCurrentProcess(); return p.StartTime.ToUniversalTime(); } }

    public ClaudeApprovalWaitTests()
    {
        broker = new ClaudeApprovalBroker(clock, TimeSpan.FromSeconds(100));
        questions = new ClaudeApprovalQuestions(broker, clock);
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(root);
        fixture.CopilotSession(Session, Environment.ProcessId);
        fixture.Processes.Run(AgentKind.Copilot, Environment.ProcessId);
        source = new SessionSource(fixture.Options(), fixture.Processes);
        await source.RefreshAsync();
        sessions = new SessionService(source, new MachineInfo("machine1", "Fixture", "windows", "0.1.0"));
        store = new AgentCredentials(root, "machine1", clock, logs.Add, (_, _) => true);
    }

    public async Task DisposeAsync()
    {
        foreach (var s in servers) { await s.DisposeAsync(); }
        await source.DisposeAsync();
        fixture.Dispose();
        Directory.Delete(root, true);
    }

    // The host's pipe, with or without the op (without is how it runs today).
    string Serve(bool on)
    {
        var folder = Path.Combine(root, on ? "on" : "off");
        Directory.CreateDirectory(folder);
        servers.Add(LocalServer.Start(LocalEndpoint.For(folder), LocalApi.Handler(sessions, null!, callers, logs.Add, credentials: store,
            approvalWait: on ? new ClaudeApprovalWait(questions) : null)));
        return folder;
    }

    // A connection that has passed agent.hello as the adopted session, or not.
    async Task<LocalChannel> ConnectAsync(string folder, bool hello = true)
    {
        store.Adopt(Session, Environment.ProcessId, Started, AgentProtocol.ScopeRead);
        var ch = await LocalClient.ConnectAsync(LocalEndpoint.For(folder));
        if (!hello) { return ch; }
        var claim = await ch.CallAsync<AgentCredentialResult>(AgentProtocol.Credential);
        await ch.CallAsync(AgentProtocol.Hello, new AgentHelloRequest { Token = claim.Token });
        return ch;
    }

    // The hook's event as text; the tool input is written out first so its text, which the request id is made of, is known.
    static string Input(string command) => JsonSerializer.Serialize(new { command });

    static string Event(string command, string tool = "Bash", string session = Session, string hook = "PermissionRequest", string? input = null) =>
        $$"""{"hook_event_name":{{JsonSerializer.Serialize(hook)}},"session_id":{{JsonSerializer.Serialize(session)}},"tool_name":{{JsonSerializer.Serialize(tool)}},"tool_input":{{input ?? Input(command)}}}""";

    // The id ClaudeApproval.RequestId gives the same prompt, written out again here so the two cannot drift apart.
    static string Id(string command, string tool = "Bash", string session = Session, string? input = null) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{session}\n{tool}\n{input ?? Input(command)}")))[..16].ToLowerInvariant();

    // The text the host lists (#9707), written out again here: the host's header with the tool named (its punctuation escaped), then the command or the
    // whole input in a block whose fence is longer than any run of backticks in it, the shape every card draws as written.
    static string Listed(string command, string tool = "Bash")
    {
        command = command.Replace("\r\n", "\n");
        var fence = new string('`', Math.Max(3, System.Text.RegularExpressions.Regex.Matches(command, "`+").Select(m => m.Length + 1).DefaultIfEmpty(0).Max()));
        var name = string.Concat(tool.Select(c => char.IsAsciiLetterOrDigit(c) || c > '~' || c < '!' ? c.ToString() : "\\" + c));
        return $"Allow **{name}**?\n\n{fence}\n{command}\n{fence}";
    }

    // The digest of the text the host shows: the listed text after escaping.
    static string Shown(string command, string tool = "Bash") => ClaudeApprovalBroker.Digest(ShownText.Reveal(Listed(command, tool), rightToLeft: true));

    static string? Verdict(JsonElement reply) => reply.GetProperty("verdict").GetString();
    static string? Reason(JsonElement reply) => reply.TryGetProperty("reason", out var r) ? r.GetString() : null;

    // Waiting once the broker answers another text's digest with "shown", not "unknown".
    async Task Waiting(string request)
    {
        for (var i = 0; i < 400; i++)
        {
            if (broker.Resolve(Person, Session, request, new string('0', 64), "allow") == ClaudeApprovalBroker.Result.Shown) { return; }
            await Task.Delay(25);
        }
        Assert.Fail("the prompt was never registered");
    }

    // The broker registers a prompt before ClaudeApprovalQuestions lists it (#9716 CCR): wait for the listing, not the registration.
    async Task<AgentBridge.Protocol.Question> Published()
    {
        for (var i = 0; i < 400; i++) { if (questions.For(Session) is { } q) { return q; } await Task.Delay(25); }
        throw new TimeoutException("the prompt was never listed");
    }

    [Fact]
    public async Task Off_the_op_is_not_available_even_to_an_agent_that_passed_hello()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: false));
        var refused = await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, new { @event = Event("echo hi") }));
        Assert.Contains("isn't available on this host", refused.Message);
    }

    [Theory]
    [InlineData(false, CallerKind.Agent)]
    [InlineData(true, CallerKind.App)]
    [InlineData(true, CallerKind.Other)]
    public async Task Only_an_agent_connection_that_passed_hello_is_heard_and_nothing_is_registered_otherwise(bool hello, CallerKind kind)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true), hello);
        callers.Kind = kind;
        await Assert.ThrowsAsync<HostErrorException>(() => ch.CallAsync(Op, new { @event = Event("echo hi") }));
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, Id("echo hi"), Shown("echo hi"), "allow"));
    }

    [Theory]
    [InlineData("allow")]
    [InlineData("deny")]
    public async Task A_persons_answer_to_the_shown_text_is_the_reply(string verdict)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var asking = ch.CallAsync(Op, new { @event = Event("echo hi") });
        await Waiting(Id("echo hi"));

        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id("echo hi"), Shown("echo hi"), verdict));

        var reply = await asking;
        Assert.Equal(verdict, Verdict(reply));
        Assert.Null(Reason(reply));
    }

    [Fact]
    public async Task The_host_derives_the_request_id_and_builds_the_shown_text_so_only_an_answer_to_what_it_showed_resolves_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        const string command = "echo ok‮ א; rm -rf /";
        var asking = ch.CallAsync(Op, new { @event = Event(command), request = "forged", session = "forged", principal = Person });
        await Waiting(Id(command));

        Assert.Equal(ClaudeApprovalBroker.Result.Shown, broker.Resolve(Person, Session, Id(command), ClaudeApprovalBroker.Digest(command), "allow"));
        Assert.Equal(ClaudeApprovalBroker.Result.Shown, broker.Resolve(Person, Session, Id(command), ClaudeApprovalBroker.Digest(ShownText.Reveal(command, rightToLeft: true)), "allow"));
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, "forged", Shown(command), "allow"));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id(command), Shown(command), "deny"));
        Assert.Equal("deny", Verdict(await asking));
    }

    [Fact]
    public async Task A_tool_with_no_command_shows_its_input_and_the_tool_name_is_part_of_what_is_shown()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        const string input = """{"file_path":"/tmp/x"}""";
        var asking = ch.CallAsync(Op, new { @event = Event("", tool: "Write", input: input) });
        await Waiting(Id("", "Write", input: input));

        Assert.Equal(ClaudeApprovalBroker.Result.Shown, broker.Resolve(Person, Session, Id("", "Write", input: input), Shown(input, "Bash"), "allow"));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id("", "Write", input: input), Shown(input, "Write"), "allow"));
        Assert.Equal("allow", Verdict(await asking));
    }

    // The person must be shown everything they allow: the command alone only for a shell tool whose other fields cannot change what runs.
    [Theory]
    [InlineData("Bash", """{"command":"echo hi","dangerouslyDisableSandbox":true}""", false)]
    [InlineData("Bash", """{"command":"echo hi","run_in_background":true}""", false)]
    [InlineData("Bash", """{"command":"rm x","command":"echo hi"}""", false)]
    [InlineData("Bash", """{"command":"echo hi","description":{"delete":true}}""", false)]
    [InlineData("Bash", """{"command":"echo hi","timeout":"never"}""", false)]
    [InlineData("mcp__x__run", """{"command":"echo hi","delete":true}""", false)]
    [InlineData("mcp__x__run", """{"command":"echo hi"}""", false)]
    [InlineData("Bash", """{"command":"echo hi","description":"says hi","timeout":5000}""", true)]
    [InlineData("PowerShell", """{"command":"echo hi"}""", true)]
    public async Task Only_a_known_shell_tool_with_harmless_other_fields_is_shown_as_its_command_alone(string tool, string input, bool commandAlone)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var asking = ch.CallAsync(Op, new { @event = Event("", tool: tool, input: input) });
        var id = Id("", tool, input: input);
        await Waiting(id);

        Assert.Equal(ClaudeApprovalBroker.Result.Shown, broker.Resolve(Person, Session, id, Shown(commandAlone ? input : "echo hi", tool), "allow"));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, id, Shown(commandAlone ? "echo hi" : input, tool), "allow"));
        Assert.Equal("allow", Verdict(await asking));
    }

    [Fact]
    public async Task An_event_for_another_session_than_the_connections_is_none_caller_and_nothing_is_registered()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var reply = await ch.CallAsync(Op, new { @event = Event("echo hi", session: "99999999-9999-4999-9999-999999999999") });

        Assert.Equal(("none", "caller"), (Verdict(reply), Reason(reply)));
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, Id("echo hi"), Shown("echo hi"), "allow"));
    }

    [Fact]
    public async Task A_prompt_already_waiting_is_never_replaced_by_a_second_ask_which_is_none_busy()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var first = ch.CallAsync(Op, new { @event = Event("echo hi") });
        await Waiting(Id("echo hi"));

        var second = await ch.CallAsync(Op, new { @event = Event("echo hi") });

        Assert.Equal(("none", "busy"), (Verdict(second), Reason(second)));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id("echo hi"), Shown("echo hi"), "allow"));
        Assert.Equal("allow", Verdict(await first));
    }

    // The broker refuses text that is not well-formed (a lone surrogate) with an ArgumentException: that is an ask the hook cannot be answered for, not a host fault.
    [Fact]
    public async Task A_command_with_a_lone_surrogate_is_none_bad_event_and_nothing_is_left_waiting()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var bad = Event("echo hi").Replace("echo hi", "echo \\ud800");

        var reply = await ch.CallAsync(Op, new { @event = bad });

        Assert.Equal(("none", "bad-event"), (Verdict(reply), Reason(reply)));
        var ok = ch.CallAsync(Op, new { @event = Event("echo ok") });
        await Waiting(Id("echo ok"));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id("echo ok"), Shown("echo ok"), "deny"));
        Assert.Equal("deny", Verdict(await ok));
    }

    // The event value itself (not the event's inner text) carries the lone surrogate escape, so the host's read of the "event" string throws, not Read's.
    [Fact]
    public async Task An_event_value_with_a_lone_surrogate_is_none_bad_event_and_the_connection_still_works()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var reply = await ch.CallAsync(Op, new { @event = new RawJson("\"\\ud800\"") });

        Assert.Equal(("none", "bad-event"), (Verdict(reply), Reason(reply)));
        var ok = ch.CallAsync(Op, new { @event = Event("echo ok") });
        await Waiting(Id("echo ok"));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id("echo ok"), Shown("echo ok"), "deny"));
        Assert.Equal("deny", Verdict(await ok));
    }

    // Written to the wire as given: the serializer would otherwise refuse, or unescape, a lone surrogate.
    [JsonConverter(typeof(RawJsonConverter))]
    sealed record RawJson(string Text);

    sealed class RawJsonConverter : JsonConverter<RawJson>
    {
        public override RawJson Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => throw new NotSupportedException();
        public override void Write(Utf8JsonWriter writer, RawJson value, JsonSerializerOptions options) => writer.WriteRawValue(value.Text, skipInputValidation: true);
    }

    [Fact]
    public async Task No_answer_by_the_deadline_is_none_timeout_and_a_late_answer_is_unknown()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var asking = ch.CallAsync(Op, new { @event = Event("echo hi") });
        await Waiting(Id("echo hi"));

        clock.Advance(TimeSpan.FromSeconds(100));

        var reply = await asking;
        Assert.Equal(("none", "timeout"), (Verdict(reply), Reason(reply)));
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, Id("echo hi"), Shown("echo hi"), "allow"));
    }

    [Fact]
    public async Task A_prompt_that_would_be_shown_cut_is_none_truncated_at_once_and_never_registered()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var command = new string('x', ClaudeApprovalBroker.PreviewMax + 1);

        var reply = await ch.CallAsync(Op, new { @event = Event(command) }).WaitAsync(Bound);

        Assert.Equal(("none", "truncated"), (Verdict(reply), Reason(reply)));
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, Id(command), Shown(command), "allow"));
    }

    [Fact]
    public async Task The_hook_going_away_withdraws_its_prompt_so_nobody_answers_one_nobody_waits_for()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var ch = await ConnectAsync(Serve(on: true));
        _ = ch.CallAsync(Op, new { @event = Event("echo hi") }).ContinueWith(_ => { }, TaskScheduler.Default);
        await Waiting(Id("echo hi"));

        await ch.DisposeAsync();

        ClaudeApprovalBroker.Result Peek() => broker.Resolve(Person, Session, Id("echo hi"), new string('0', 64), "allow"); // a wrong digest never answers it
        for (var i = 0; i < 400 && Peek() != ClaudeApprovalBroker.Result.Unknown; i++) { await Task.Delay(25); }
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, Id("echo hi"), Shown("echo hi"), "allow"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("""{"hook_event_name":"PermissionRequest","tool_name":"Bash","tool_input":{"command":"x"}}""")]
    [InlineData("""{"hook_event_name":"PermissionRequest","session_id":"88888888-8888-4888-8888-888888888888","tool_input":{"command":"x"}}""")]
    [InlineData("""{"hook_event_name":"PermissionRequest","session_id":"88888888-8888-4888-8888-888888888888","tool_name":7,"tool_input":{"command":"x"}}""")]
    [InlineData("""{"hook_event_name":"PreToolUse","session_id":"88888888-8888-4888-8888-888888888888","tool_name":"Bash","tool_input":{"command":"x"}}""")]
    [InlineData("""{"session_id":"88888888-8888-4888-8888-888888888888","tool_name":"Bash","tool_input":{"command":"x"}}""")]
    public async Task A_malformed_or_unknown_event_is_none_bad_event_and_nothing_is_registered(string text)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));

        var reply = await ch.CallAsync(Op, new { @event = text }).WaitAsync(Bound);

        Assert.Equal(("none", "bad-event"), (Verdict(reply), Reason(reply)));
        Assert.Equal(ClaudeApprovalBroker.Result.Unknown, broker.Resolve(Person, Session, Id("x"), Shown("x"), "allow"));
    }

    // #9707: an ordinary command (a pipe, a star, a backslash, an ampersand, backticks) is listed in a block, so a card's shape check draws it as written and offers
    // Approve and Deny; as bare "Bash: ls | sort" the no-block rule (a table pipe) left it to the machine.
    [Theory]
    [InlineData("Bash", "ls | sort", null)]
    [InlineData("Bash", "rm -rf *tmp* && echo a\\b", null)]
    [InlineData("Bash", "echo `date` ```not a fence```", null)]
    [InlineData("PowerShell", "Get-Item x |\r\n  Select-Object Name", null)]
    [InlineData("mcp__x__run", "", """{"q":"a|b","r":"[ok](x)"}""")]
    public async Task An_ordinary_prompt_is_listed_in_a_block_that_a_card_draws_as_written(string tool, string command, string? input)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var asking = ch.CallAsync(Op, new { @event = Event(command, tool: tool, input: input) });
        await Waiting(Id(command, tool, input: input));

        var listed = await Published();
        Assert.Equal(ShownText.Reveal(Listed(input ?? command, tool), rightToLeft: true), listed.Message);
        Assert.False(ShownText.HasMisleadingReference(listed.Message));
        Assert.True(ApprovalShape.DrawsAsWritten(ShownText.Reveal(listed.Message, rightToLeft: true)));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id(command, tool, input: input), Shown(input ?? command, tool), "deny"));
        Assert.Equal("deny", Verdict(await asking));
    }

    // Still answered at the machine, by the cards' own check: a line of the command shaped as a fence, on which renderers disagree where the block ends.
    [Theory]
    [InlineData("echo hi\n```\nrm -rf /")]
    [InlineData("cat <<EOF\n~~~\nEOF")]
    public async Task A_command_with_a_line_shaped_as_a_fence_is_still_left_to_the_machine(string command)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var asking = ch.CallAsync(Op, new { @event = Event(command) });
        await Waiting(Id(command));

        Assert.False(ApprovalShape.DrawsAsWritten(ShownText.Reveal((await Published()).Message, rightToLeft: true)));
        Assert.Equal(ClaudeApprovalBroker.Result.Accepted, broker.Resolve(Person, Session, Id(command), Shown(command), "deny"));
        Assert.Equal("deny", Verdict(await asking));
    }

    // The bound is on the text listed, header and fences included.
    [Fact]
    public async Task A_command_whose_listed_text_is_just_past_the_bound_is_none_truncated()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var command = new string('x', ClaudeApprovalBroker.PreviewMax - Listed("").Length + 1);

        var reply = await ch.CallAsync(Op, new { @event = Event(command) }).WaitAsync(Bound);

        Assert.Equal(("none", "truncated"), (Verdict(reply), Reason(reply)));
    }

    [Fact]
    public async Task A_request_with_no_event_text_or_one_over_sixteen_kibibytes_is_none_bad_event()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var ch = await ConnectAsync(Serve(on: true));
        var tooBig = Event(new string('x', ClaudeApprovalWait.MaxEvent));

        foreach (var request in new object[] { new { }, new { @event = 7 }, new { @event = tooBig }, new { command = "echo hi" } })
        {
            var reply = await ch.CallAsync(Op, request).WaitAsync(Bound);
            Assert.Equal(("none", "bad-event"), (Verdict(reply), Reason(reply)));
        }
    }

    sealed class Callers : ICallerGuard
    {
        public CallerKind Kind { get; set; } = CallerKind.Other;
        public Caller Classify(AgentBridge.Transport.IProtocolChannel channel, bool fresh = false) => new(Kind, "fixture");
    }
}
