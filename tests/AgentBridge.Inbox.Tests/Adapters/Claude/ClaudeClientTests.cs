using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Claude;
using AgentBridge.Inbox.Adapters.Copilot;
using Xunit;

// Plays `claude -p` with stream-json both ways in memory; never a live runtime. The lines are copied from the live capture of Claude Code
// 2.1.341 (Dec 16), trimmed, with ids and paths replaced by neutral ones. The capture files cut the tail of every result line, the
// initialize answer and system/init: those members are as the capture's findings give them from the raw lines.
public sealed class ClaudeClientTests
{
    // A bound for what must happen, never one a test waits out: generous enough for a loaded CI runner (#9655).
    internal static readonly TimeSpan Within = TimeSpan.FromSeconds(30);
    internal const string Session = "00000000-0000-4000-8000-000000000001", A = "11111111-1111-4111-8111-111111111111", B = "22222222-2222-4222-8222-222222222222";
    internal sealed class FakeClaude : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        int asked, said;
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) { Interlocked.Increment(ref asked); return await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null; }
        // Returns once every line said so far was handled: the client is back asking for the one after them.
        public async Task Handled() { for (var i = 0; Volatile.Read(ref asked) <= Volatile.Read(ref said) && i < 1000; i++) { await Task.Delay(5); } }
        public bool FailWrites; // the stream stays open but writes fail
        public Exception? FailWith; // the write throws this, whatever it is
        public volatile bool Holding; // a write reached Hold and waits there
        public readonly TaskCompletionSource Reached = new(TaskCreationOptions.RunContinuationsAsynchronously); // completes as Holding is set
        public Task? Hold; // while set and not complete, a write waits here, holding the client's write lock
        public readonly List<string> Written = []; // every line the client wrote, in order
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (Hold is { } held) { Holding = true; Reached.TrySetResult(); await held; }
            if (FailWith is { } thrown) { throw thrown; }
            if (FailWrites) { throw new IOException("write failed"); }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); } // a line is read only after earlier ones were taken
            lock (Written) { Written.Add(line); }
            await fromClient.Writer.WriteAsync(line, ct);
            if (QueuesAtOnce && JsonDocument.Parse(line).RootElement is var m && m.GetProperty("type").GetString() == "user") { Lifecycle(m.GetProperty("uuid").GetString()!, "queued"); }
        }
        public bool QueuesAtOnce; // as the runtime does within milliseconds: every user message written is named "queued" without being asked
        public async Task<string> Next() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(Within);
        public async Task<bool> Silent() { await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) { Interlocked.Increment(ref said); toClient.Writer.TryWrite(json); }
        public void Answer(string request, string subtype = "success", string capabilities = """["ui_surface_v1","get_usage_detached_v1","rewind_replaces_restart_v1"]""") =>
            Say("""{"type":"control_response","response":{"subtype":"SUBTYPE","request_id":"ID","response":{"capabilities":CAPS,"pid":4242}}}"""
                .Replace("SUBTYPE", subtype).Replace("ID", JsonDocument.Parse(request).RootElement.GetProperty("request_id").GetString()).Replace("CAPS", capabilities));
        public void Lifecycle(string uuid, string state, string session = Session) =>
            Say("""{"type":"command_lifecycle","command_uuid":"UUID","state":"STATE","uuid":"99999999-9999-4999-8999-999999999999","session_id":"SESSION","written_at":"2026-12-17T03:56:42.599Z"}"""
                .Replace("UUID", uuid).Replace("STATE", state).Replace("SESSION", session));
        public void Result(string subtype, string[] uuids, bool isError = false, string reason = "completed", string session = Session) =>
            Say("""{"duration_api_ms":1909,"stop_reason":"end_turn","session_id":"SESSION","total_cost_usd":0.00454809,"usage":{"input_tokens":4},"permission_denials":[],"terminal_reason":"REASON","type":"result","subtype":"SUBTYPE","is_error":ERROR,"user_message_uuids":UUIDS}"""
                .Replace("SESSION", session).Replace("REASON", reason).Replace("SUBTYPE", subtype).Replace("ERROR", isError ? "true" : "false").Replace("UUIDS", JsonSerializer.Serialize(uuids)));
        // system/init as written at the start of each turn; this list, not the initialize answer's, is where msg_lifecycle_v1 is declared.
        public void TurnInit(string capabilities = """["interrupt_receipt_v1","msg_lifecycle_v1","lifecycle_idle_v1"]""", string session = Session) =>
            Say("""{"type":"system","subtype":"init","session_id":"SESSION","cwd":"C:\\work","model":"claude-haiku-5-5","permissionMode":"default","capabilities":CAPS}""".Replace("SESSION", session).Replace("CAPS", capabilities));
        public void Close() => toClient.Writer.Complete();
    }
    // A permission request as captured (AskUserQuestion), and the runtime's echo of the answer the capture's harness wrote to it.
    internal const string CanUseTool = """{"type":"control_request","request_id":"33333333-3333-4333-8333-333333333333","request":{"subtype":"can_use_tool","tool_name":"AskUserQuestion","display_name":"AskUserQuestion","input":{"questions":[{"question":"Which colour?","header":"Colour","options":[{"label":"Red","description":"Choose red"},{"label":"Blue","description":"Choose blue"}],"multiSelect":false}]},"tool_use_id":"toolu_01","requires_user_interaction":true}}""";
    const string Echo = """{"type":"control_response","response":{"subtype":"success","request_id":"33333333-3333-4333-8333-333333333333","response":{"behavior":"allow","updatedInput":{"file_path":"C:\\work\\note.txt","content":"hi"}}}}""";
    // A permission request as captured (Write, in a folder the owner's rules do not already allow), with its offer to change the session's mode.
    internal const string CanUseWrite = """{"type":"control_request","request_id":"66666666-6666-4666-8666-666666666666","request":{"subtype":"can_use_tool","tool_name":"Write","display_name":"Write","input":{"file_path":"C:\\work\\note.txt","content":"hi"},"description":"note.txt","permission_suggestions":[{"type":"setMode","mode":"acceptEdits","destination":"session"}],"tool_use_id":"toolu_02"}}""";
    // A tool's result as captured, for a call the person allowed, denied, or the owner's own rules allowed: tool_result_meta names the call and the decision.
    internal static string ToolResult(string tool, string decision, string source, string session = Session) =>
        """{"type":"user","message":{"role":"user","content":[{"type":"tool_result","content":"ok","tool_use_id":"TOOL"}]},"parent_tool_use_id":null,"session_id":"SESSION","uuid":"55555555-5555-4555-8555-555555555555","tool_use_result":"ok","tool_result_meta":[{"id":"TOOL","permission_decision":{"decision":"DECISION","source":"SOURCE"}}]}"""
            .Replace("TOOL", tool).Replace("SESSION", session).Replace("DECISION", decision).Replace("SOURCE", source);
    // Line types the adapter core has no use for, as captured; then lines of a known type whose members are missing or of another kind.
    internal static readonly string[] PassedOver =
    [
        """{"type":"system","subtype":"hook_started","hook_id":"44444444-4444-4444-8444-444444444444","hook_name":"SessionStart:startup","hook_event":"SessionStart","uuid":"55555555-5555-4555-8555-555555555555","session_id":"00000000-0000-4000-8000-000000000001","written_at":"2026-12-17T03:56:42.520Z"}""",
        """{"type":"system","subtype":"task_started","task_id":"bk1","run_id":"r1","tool_use_id":"toolu_01","description":"Wait 10 seconds","is_backgrounded":false,"task_type":"local_bash","uuid":"55555555-5555-4555-8555-555555555555","session_id":"00000000-0000-4000-8000-000000000001","written_at":"2026-12-17T03:56:46.619Z"}""",
        """{"type":"system","subtype":"thinking_tokens","estimated_tokens":50,"estimated_tokens_delta":50,"session_id":"00000000-0000-4000-8000-000000000001","uuid":"55555555-5555-4555-8555-555555555555","user_message_uuid":"11111111-1111-4111-8111-111111111111"}""",
        """{"type":"assistant","message":{"model":"claude-haiku-5-5","id":"msg_01","type":"message","role":"assistant","content":[{"type":"text","text":"LATER"}],"container":null,"stop_reason":null},"session_id":"00000000-0000-4000-8000-000000000001"}""",
        """{"type":"user","message":{"role":"user","content":[{"type":"text","text":"Reply with the single word LATER."}]},"session_id":"00000000-0000-4000-8000-000000000001","parent_tool_use_id":null,"uuid":"11111111-1111-4111-8111-111111111111","timestamp":"2026-12-17T03:58:54.736Z","isReplay":true}""",
        """{"type":"user","message":{"role":"user","content":[{"tool_use_id":"toolu_01","type":"tool_result","content":"(PowerShell completed with no output)","is_error":false}]},"parent_tool_use_id":null,"session_id":"00000000-0000-4000-8000-000000000001","uuid":"55555555-5555-4555-8555-555555555555","tool_use_result":{"stdout":"","stderr":"","interrupted":false,"isImage":false}}""",
        Echo,
        """{"type":"control_cancel_request"}""", """{"type":"user","tool_result_meta":[{"id":"toolu_01"},{"permission_decision":{"decision":"accept"}},7],"session_id":"00000000-0000-4000-8000-000000000001"}""",
        """{"type":"command_lifecycle","command_uuid":7,"state":"queued"}""", """{"type":"command_lifecycle","command_uuid":"11111111-1111-4111-8111-111111111111","state":{"now":"queued"}}""",
        """{"type":"control_request","request":{"subtype":"can_use_tool"}}""", """{"type":"control_response","response":"success"}""", """{"type":"system","subtype":7}""",
        """{"type":5,"state":"queued"}""", """{"type":"a_line_type_from_a_later_version","command_uuid":"11111111-1111-4111-8111-111111111111","state":"queued"}""", "{}", "[1,2]", "\"text\"", "7",
    ];
    readonly FakeClaude fake = new();
    readonly ClaudeClient client;
    readonly Channel<string> seen = Channel.CreateUnbounded<string>();
    public ClaudeClientTests()
    {
        client = new(fake);
        client.Lifecycle += l => seen.Writer.TryWrite($"lifecycle {l.Uuid} {l.State} {l.SessionId}");
        client.Result += r => seen.Writer.TryWrite($"result {r.Subtype} {r.IsError} {r.TerminalReason} [{string.Join(",", r.UserMessageUuids)}] {r.SessionId}");
        client.TurnInit += i => seen.Writer.TryWrite($"init {i.SessionId} [{string.Join(",", i.Capabilities)}]");
        client.Requested += r => seen.Writer.TryWrite($"request {r.RequestId} {r.Subtype} {r.Request.GetProperty("input").GetProperty("questions")[0].GetProperty("question").GetString()}");
        client.Withdrawn += r => seen.Writer.TryWrite($"withdrawn {r}");
        client.ToolResult += t => seen.Writer.TryWrite($"tool {t.ToolUseId} {t.Decision} {t.Source} {t.SessionId}");
        client.Closed += () => seen.Writer.TryWrite("closed");
        _ = client.RunAsync();
    }
    async Task<string> Seen() => await seen.Reader.ReadAsync().AsTask().WaitAsync(Within);

    [Fact]
    public async Task Initialize_writes_the_captured_request_and_returns_the_capabilities_of_the_answer_naming_its_id()
    {
        var init = client.InitializeAsync(default);
        var request = await fake.Next();
        Assert.Equal("""{"type":"control_request","request_id":"bridge-1","request":{"subtype":"initialize","hooks":null}}""", request);
        fake.Say(Echo); // an answer naming another request id, which the runtime really writes, completes nothing
        fake.Answer(request);
        Assert.Equal<string>(["ui_surface_v1", "get_usage_detached_v1", "rewind_replaces_restart_v1"], await init.WaitAsync(Within));
        var second = client.InitializeAsync(default);
        fake.Answer(await fake.Next(), capabilities: """{"ui_surface_v1":true}""");
        Assert.Empty(await second.WaitAsync(Within)); // capabilities in any other shape name nothing
    }
    [Fact] // Not captured: no refused control request was seen. Anything but "success" fails the request.
    public async Task A_control_answer_that_is_not_a_success_fails_the_request()
    {
        var init = client.InitializeAsync(default);
        fake.Answer(await fake.Next(), subtype: "error");
        Assert.Equal("error", (await Assert.ThrowsAsync<ClaudeException>(() => init.WaitAsync(Within))).Subtype);
    }
    [Fact]
    public async Task A_user_message_is_written_as_the_captured_line_with_a_priority_only_when_one_is_given()
    {
        await client.SendUserAsync(A, Session, "Reply with the single word LATER.", "later", default).WaitAsync(Within);
        Assert.Equal("""{"type":"user","uuid":"11111111-1111-4111-8111-111111111111","session_id":"00000000-0000-4000-8000-000000000001","parent_tool_use_id":null,"message":{"role":"user","content":[{"type":"text","text":"Reply with the single word LATER."}]},"priority":"later"}""", await fake.Next());
        // Text with quotes, line breaks and non-ASCII stays one line and reads back unchanged.
        var text = "say \"hi\"\r\nthen é 🚀 \u2028 </script>";
        await client.SendUserAsync(B, Session, text, null, default).WaitAsync(Within);
        var line = await fake.Next();
        var m = JsonDocument.Parse(line).RootElement;
        Assert.Equal((false, false, text), (line.AsSpan().IndexOfAny("\r\n\u2028") >= 0, m.TryGetProperty("priority", out _), m.GetProperty("message").GetProperty("content")[0].GetProperty("text").GetString()));
    }
    [Fact]
    public async Task A_withdrawn_request_and_a_tool_results_decision_are_surfaced_and_an_answer_is_written_as_the_captured_line_unless_it_is_no_longer_wanted()
    {
        fake.Say("""{"type":"control_cancel_request","request_id":"66666666-6666-4666-8666-666666666666"}""");
        fake.Say(ToolResult("toolu_02", "reject", "user_reject"));
        // As captured after an interrupt: the call never ran, and nothing was decided about it.
        fake.Say("""{"type":"user","message":{"role":"user","content":[]},"session_id":"00000000-0000-4000-8000-000000000001","tool_result_meta":[{"id":"toolu_03","non_execution_kind":"user-rejected","call_ended":"stopped_before_run"}]}""");
        fake.Say(ToolResult("toolu_01", "accept", "user_temporary"));
        Assert.Equal<string>(["withdrawn 66666666-6666-4666-8666-666666666666", $"tool toolu_02 reject user_reject {Session}", $"tool toolu_01 accept user_temporary {Session}"], [await Seen(), await Seen(), await Seen()]);
        Assert.True(await client.RespondAsync("66666666-6666-4666-8666-666666666666", """{"behavior":"deny","message":"The owner did not allow this."}""", default).WaitAsync(Within));
        Assert.Equal("""{"type":"control_response","response":{"subtype":"success","request_id":"66666666-6666-4666-8666-666666666666","response":{"behavior":"deny","message":"The owner did not allow this."}}}""", await fake.Next());
        // The id is the runtime's text, so it is encoded; and an answer whose request is gone by the time it holds the line is not written.
        Assert.True(await client.RespondAsync("a\"b\nc", "{}", default, () => true).WaitAsync(Within));
        Assert.Equal("""{"type":"control_response","response":{"subtype":"success","request_id":"a\u0022b\nc","response":{}}}""", await fake.Next());
        Assert.False(await client.RespondAsync("gone", "{}", default, () => false).WaitAsync(Within));
        Assert.Equal("not-written", (await Assert.ThrowsAsync<ClaudeException>(() => client.RequestAsync(new("interrupt"), ClaudeJson.Default.ClaudeInterrupt, default, () => false).WaitAsync(Within))).Subtype);
        Assert.True(await fake.Silent());
    }
    [Fact]
    public async Task Captured_lines_surface_lifecycle_result_turn_start_and_permission_requests_and_every_other_line_is_passed_over()
    {
        foreach (var line in PassedOver) { fake.Say(line); }
        fake.TurnInit();
        fake.TurnInit(capabilities: """{"msg_lifecycle_v1":true}"""); // capabilities in any other shape name nothing
        foreach (var state in new[] { "queued", "started", "completed", "cancelled" }) { fake.Lifecycle(A, state); }
        fake.Say(CanUseTool);
        fake.Result("success", [A, B]);
        fake.Result("error_during_execution", [B], isError: true, reason: "aborted_tools");
        fake.Say("""{"type":"result","user_message_uuids":[7,"22222222-2222-4222-8222-222222222222"],"is_error":"yes"}""");
        var all = new List<string>();
        while (all.Count < 10) { all.Add(await Seen()); }
        Assert.Equal<string>([$"init {Session} [interrupt_receipt_v1,msg_lifecycle_v1,lifecycle_idle_v1]", $"init {Session} []", $"lifecycle {A} queued {Session}", $"lifecycle {A} started {Session}", $"lifecycle {A} completed {Session}", $"lifecycle {A} cancelled {Session}",
            "request 33333333-3333-4333-8333-333333333333 can_use_tool Which colour?", $"result success False completed [{A},{B}] {Session}",
            $"result error_during_execution True aborted_tools [{B}] {Session}", $"result  False  [{B}] "], all);
    }
    // #8493: an assistant line's tool call, as the runtime writes it before running the tool (a long Bash then streams nothing until its result).
    internal static string ToolUse(string tool, string session = Session) =>
        """{"type":"assistant","message":{"model":"claude-haiku-5-5","id":"msg_02","type":"message","role":"assistant","content":[{"type":"text","text":"Running it."},{"type":"tool_use","id":"TOOL","name":"Bash","input":{"command":"sleep 3600"}}]},"parent_tool_use_id":null,"session_id":"SESSION"}"""
            .Replace("TOOL", tool).Replace("SESSION", session);
    // #8493: every JSON line is activity, with the session it names and the tool calls it starts and finishes; a line that is not JSON is not.
    [Fact]
    public async Task Every_json_line_is_activity_naming_its_session_and_the_tool_calls_it_starts_and_finishes()
    {
        var heard = Channel.CreateUnbounded<string>();
        client.Activity += a => heard.Writer.TryWrite($"{a.SessionId}|{string.Join(",", a.Started)}|{string.Join(",", a.Finished)}");
        fake.Say("not json");
        fake.Say(ToolUse("toolu_03"));
        fake.Say(ToolResult("toolu_03", "accept", "config", session: "other"));
        fake.Say("""{"type":"control_cancel_request","request_id":"r1"}""");
        fake.Say(PassedOver[3]);
        var all = new List<string>();
        while (all.Count < 4) { all.Add(await heard.Reader.ReadAsync().AsTask().WaitAsync(Within)); }
        Assert.Equal<string>([$"{Session}|toolu_03|", "other||toolu_03", "||", $"{Session}||"], all);
    }
    // #7800: one stray line must not end a session. The lines after it are still read, and a pending request is still answered.
    [Theory]
    [InlineData("claude: a line that is not JSON")]
    [InlineData("")]
    [InlineData("{\"type\":\"command_lifecycle\",")]
    public async Task A_line_that_is_not_json_is_passed_over_and_the_lines_after_it_are_still_read(string line)
    {
        var init = client.InitializeAsync(default);
        var request = await fake.Next();
        fake.Say(line);
        fake.Answer(request);
        fake.Lifecycle(A, "queued");
        Assert.Equal(3, (await init.WaitAsync(Within)).Count);
        Assert.Equal($"lifecycle {A} queued {Session}", await Seen());
        await client.SendUserAsync(A, Session, "still open", "later", default).WaitAsync(Within);
        Assert.Contains("still open", await fake.Next());
    }
    [Fact] // #8377 review: a write its caller waited on that fails may have left part of a line, so a write queued behind it writes nothing.
    public async Task A_failed_write_closes_the_client_and_a_write_queued_behind_it_writes_nothing()
    {
        var hold = new TaskCompletionSource();
        fake.Hold = hold.Task;
        var first = client.RequestAsync(new("interrupt"), ClaudeJson.Default.ClaudeInterrupt, default);
        await fake.Reached.Task.WaitAsync(Within);
        var queued = client.SendUserAsync(A, Session, "behind", "later", default);
        fake.Hold = null;
        hold.TrySetException(new IOException("the pipe broke part-way"));
        await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(Within));
        await Assert.ThrowsAsync<ClaudeClosedException>(() => queued.WaitAsync(Within));
        Assert.True(await fake.Silent());
    }
    [Fact]
    public async Task A_closed_stream_ends_the_read_and_fails_what_is_pending_and_every_later_write()
    {
        var init = client.InitializeAsync(default);
        await fake.Next();
        fake.Close();
        await Assert.ThrowsAsync<IOException>(() => init.WaitAsync(Within));
        Assert.Equal("closed", await Seen());
        await Assert.ThrowsAsync<ClaudeClosedException>(() => client.SendUserAsync(A, Session, "late", "later", default).WaitAsync(Within));
        Assert.True(await fake.Silent() && !seen.Reader.TryPeek(out _));
    }
}
