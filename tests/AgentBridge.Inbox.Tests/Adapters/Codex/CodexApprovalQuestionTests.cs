using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;

// X6 approvals, first part: the app-server's requests to approve one command or one file change become open questions with exactly
// two answers and the call's input as data. The shapes are the installed Codex's generated schema (CommandExecutionRequestApprovalParams,
// FileChangeRequestApprovalParams, ItemStartedNotification, FileChangePatchUpdatedNotification; cli 0.178.0, read Dec 16). No approval
// has been seen live: the server is played in memory.
public sealed class CodexApprovalQuestionTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        int said, asked;
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref asked);
            return await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        }
        // The client reads a line, handles it where it stands, then asks for the next: one more ask than lines said means every
        // line said so far has been handled (as in CodexUserInputQuestionTests; a fixed pause loses to a loaded runner).
        public async Task Handled()
        {
            for (var until = DateTime.UtcNow + Within; Volatile.Read(ref asked) <= Volatile.Read(ref said); await Task.Delay(5))
            {
                if (DateTime.UtcNow > until) { throw new TimeoutException($"the client handled {Volatile.Read(ref asked) - 1} of the {Volatile.Read(ref said)} lines said within {Within}"); }
            }
        }
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(Within)).RootElement;
        public async Task<bool> Silent() { await Handled(); await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        // A line said to a closed stream is never read, so it is not counted.
        public void Say(string json) { Interlocked.Increment(ref said); if (!toClient.Writer.TryWrite(json)) { Interlocked.Decrement(ref said); } }
        public void Reply(JsonElement request, string result) => Say($$"""{"id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Close() => toClient.Writer.Complete();
    }
    static readonly TimeSpan Within = TimeSpan.FromSeconds(5);
    // Spaced and ordered as no serializer here would write it: what is carried is the server's own text, not a re-rendering.
    const string Command = """{"threadId":"thr_1", "turnId":"turn_1","itemId":"call_1","startedAtMs":1765900000000,"command":"git  push --force","cwd":"C:\\work\\repo","reason":"needs the network","commandActions":[{"type":"unknown","command":"git  push --force"}],"proposedExecpolicyAmendment":["git","push"]}""";
    const string Changes = """[{"path":"C:\\work\\repo\\a.txt", "kind":{"type":"update","move_path":null},"diff":"@@ -1 +1 @@\n-old\n+new\n"}]""";
    const string Patch = """{"threadId":"thr_1","turnId":"turn_1","itemId":"patch_1","startedAtMs":1765900000001,"reason":null,"grantRoot":null}""";
    const string Size = """{"id":"size","header":"Size","question":"Which size?","options":[{"label":"Small","description":"Compact"},{"label":"Large","description":"Roomy"}]}""";
    readonly FakeServer server = new();
    CodexAppServerAdapter adapter;
    public CodexApprovalQuestionTests() => adapter = new(new CodexClient(server), @"C:\work");

    static Envelope Env(string text, Verb verb = Verb.Append, Guid? question = null) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, verb, MessageClass.Normal, Schedule.NextTurn, question is null ? null : "turn_1", question is null ? null : 0, question,
        "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;

    async Task<JsonElement> Negotiated()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        var start = await server.Next();
        server.Reply(start, """{"thread":{"id":"thr_1"}}""");
        await negotiate.WaitAsync(Within);
        return start;
    }
    async Task InTurn()
    {
        await Negotiated();
        var send = adapter.SendAsync(Env("do it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");
        await send.WaitAsync(Within);
    }
    void Request(string id, string method, string parameters) => server.Say("{\"id\":" + id + ",\"method\":\"" + method + "\",\"params\":" + parameters + "}");
    void AskCommand(string id = "7", string parameters = Command) => Request(id, "item/commandExecution/requestApproval", parameters);
    void AskPatch(string id = "8", string parameters = Patch) => Request(id, "item/fileChange/requestApproval", parameters);
    void Started(string changes = Changes, string turn = "turn_1", string type = "fileChange") => server.Say(
        """{"method":"item/started","params":{"threadId":"thr_1","turnId":"TURN","startedAtMs":1,"item":{"type":"TYPE","id":"patch_1","status":"inProgress","changes":CHANGES}}}""".Replace("TURN", turn).Replace("TYPE", type).Replace("CHANGES", changes));
    void Updated(string changes) => server.Say("""{"method":"item/fileChange/patchUpdated","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"patch_1","changes":CHANGES}}""".Replace("CHANGES", changes));
    void AskInput(string id = "9", string item = "item_9") => Request(id, "item/tool/requestUserInput", """{"threadId":"thr_1","turnId":"turn_1","itemId":"ITEM","questions":[""".Replace("ITEM", item) + Size + "]}");
    // What is open once the client has handled everything the server has said.
    async Task<IReadOnlySet<Guid>> Open() { await server.Handled(); return (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions; }
    // A closed stream says no line, so there is nothing to count: wait for the count itself, and return what is there at the end.
    async Task<IReadOnlySet<Guid>> OpenWhen(int count)
    {
        for (var until = DateTime.UtcNow + Within; ; await Task.Delay(5))
        {
            var open = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions;
            if (open.Count == count || DateTime.UtcNow > until) { return open; }
        }
    }
    Task<List<RuntimeEvent>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).ToListAsync().AsTask().WaitAsync(Within);

    [Fact]
    public async Task A_command_approval_is_one_Permission_question_with_Allow_and_Deny_and_its_input_carried_byte_for_byte_and_opening_it_writes_nothing()
    {
        await InTurn();
        AskCommand();

        var id = Assert.Single(await Open());
        var question = adapter.Question(id)!;
        Assert.Equal((id, "call_1"), (question.Id, question.ItemId));
        var asked = Assert.Single(question.Questions);
        // The kind of call and the server's own reason; the command and its folder are in the input, never in the text.
        Assert.Equal(("Run a command: needs the network", "Permission", "Run a command: needs the network", false, false), (asked.Id, asked.Header, asked.Text, asked.Other, asked.Secret));
        Assert.Equal(["Allow", "Deny"], asked.Options!.Select(o => o.Label));
        Assert.Equal(Command, question.Input);
        var raised = (await Events(3))[^1];
        Assert.Equal(("question", id, "turn_1"), (raised.Kind, raised.QuestionId, raised.TurnId));
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task A_file_change_approval_carries_its_request_and_the_changes_the_server_last_wrote_for_that_item_byte_for_byte()
    {
        await InTurn();
        Started("""[{"path":"draft","kind":{"type":"add"},"diff":"x"}]""");
        Updated(Changes);
        AskPatch();

        var question = adapter.Question(Assert.Single(await Open()))!;
        var asked = Assert.Single(question.Questions);
        Assert.Equal(("Change files", "Permission", "patch_1"), (asked.Text, asked.Header, question.ItemId));
        Assert.Equal(["Allow", "Deny"], asked.Options!.Select(o => o.Label));
        Assert.Equal("{\"request\":" + Patch + ",\"changes\":" + Changes + "}", question.Input);
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task Changes_that_are_no_longer_the_ones_an_open_question_shows_close_it_and_nothing_is_written()
    {
        await InTurn();
        Started();
        AskCommand();
        AskInput(item: "patch_1");              // not an approval, whatever item it names
        var others = await Open();
        AskPatch();
        var id = (await Open()).Single(q => !others.Contains(q));
        Updated(Changes);                       // the same again: still what is shown
        Assert.Equal(3, (await Open()).Count);

        Updated("""[{"path":"C:\\work\\repo\\b.txt","kind":{"type":"delete"},"diff":"gone"}]""");

        Assert.Equal(others, await Open());     // another call's question, and a question that is not an approval, are not this item's
        Assert.Contains(await Events(7), e => e.Kind == "question-closed" && e.QuestionId == id);
        AskPatch();                             // the same request never reopens
        Assert.Equal(others, await Open());
        Assert.True(await server.Silent());
    }

    public static TheoryData<string, string, string> NotShown => new()
    {
        { "a command for another thread", "item/commandExecution/requestApproval", Command.Replace("thr_1", "thr_other") },
        { "a command for a turn this adapter did not start", "item/commandExecution/requestApproval", Command.Replace("turn_1", "turn_other") },
        { "a command approval with no command", "item/commandExecution/requestApproval", Command.Replace("\"command\":\"git  push --force\",", "\"command\":null,") },
        { "a command approval with no folder", "item/commandExecution/requestApproval", Command.Replace("\"cwd\":\"C:\\\\work\\\\repo\",", "") },
        { "a command approval with an empty folder", "item/commandExecution/requestApproval", Command.Replace("\"cwd\":\"C:\\\\work\\\\repo\"", "\"cwd\":\"\"") },
        { "input for a running terminal", "item/commandExecution/requestApproval", Command.Replace("\"reason\"", "\"kind\":\"writeStdin\",\"reason\"") },
        { "a managed checkpoint", "item/commandExecution/requestApproval", Command.Replace("\"reason\"", "\"kind\":\"humanCommand\",\"reason\"") },
        { "a kind that is not text", "item/commandExecution/requestApproval", Command.Replace("\"reason\"", "\"kind\":null,\"reason\"") },
        { "a managed-network prompt", "item/commandExecution/requestApproval", Command.Replace("\"reason\"", "\"networkApprovalContext\":{\"host\":\"example.com\",\"protocol\":\"https\"},\"reason\"") },
        { "a file change for an item whose changes were never read", "item/fileChange/requestApproval", Patch.Replace("patch_1", "patch_2") },
        { "a file change asking for a root for the session", "item/fileChange/requestApproval", Patch.Replace("\"grantRoot\":null", "\"grantRoot\":\"C:\\\\work\"") },
        { "a file change for another thread", "item/fileChange/requestApproval", Patch.Replace("thr_1", "thr_other") },
        { "a request for more permissions", "item/permissions/requestApproval", Command.Replace("\"reason\"", "\"permissions\":{},\"reason\"") },
        { "an MCP elicitation", "mcpServer/elicitation/request", """{"threadId":"thr_1","turnId":"turn_1","itemId":"i","serverName":"s","mode":"form","message":"m","requestedSchema":{}}""" },
        { "a dynamic tool call", "item/tool/call", """{"threadId":"thr_1","turnId":"turn_1","itemId":"i","callId":"c","tool":"t","arguments":{}}""" },
        { "the legacy command approval", "execCommandApproval", Command.Replace("\"threadId\"", "\"conversationId\":\"thr_1\",\"callId\":\"c\",\"threadId\"") },
        { "the legacy patch approval", "applyPatchApproval", Patch.Replace("\"threadId\"", "\"conversationId\":\"thr_1\",\"callId\":\"c\",\"fileChanges\":{},\"threadId\"") },
    };

    [Theory, MemberData(nameof(NotShown))]
    public async Task A_request_that_is_not_one_plain_call_shown_whole_in_this_adapters_turn_opens_nothing_and_is_left_unanswered(string what, string method, string parameters)
    {
        await InTurn();
        Started();
        Request("7", method, parameters);
        Assert.True((await Open()).Count == 0, what);
        Assert.True(await server.Silent(), what);
    }

    [Theory]
    [InlineData("[]", "turn_1", "fileChange")]            // nothing to show
    [InlineData(Changes, "turn_other", "fileChange")]     // read for another turn than the request names
    [InlineData(Changes, "turn_1", "commandExecution")]   // not a file change's
    public async Task A_file_change_whose_changes_cannot_be_shown_opens_nothing(string changes, string turn, string type)
    {
        await InTurn();
        Started(changes, turn, type);
        AskPatch();
        Assert.Empty(await Open());
    }

    [Fact]
    public async Task A_second_approval_beside_an_open_one_is_its_own_question_and_each_closes_only_with_its_own_request()
    {
        await InTurn();
        Started();
        AskCommand("7");
        AskPatch("\"req-8\"");
        AskCommand("7");                        // said again while open: still one question
        Assert.Equal(2, (await Open()).Count);

        server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":"req-8"}}""");

        Assert.Equal("call_1", adapter.Question(Assert.Single(await Open()))!.ItemId);
        AskPatch("\"req-8\"");                  // settled is settled
        Assert.Single(await Open());
        Assert.True(await server.Silent());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_approval_closes_when_its_turn_ends_or_the_stream_closes_and_the_same_request_never_reopens_it(bool streamCloses)
    {
        await InTurn();
        AskCommand();
        var id = Assert.Single(await Open());

        if (streamCloses) { server.Close(); } else { server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}"""); }

        Assert.Empty(streamCloses ? await OpenWhen(0) : await Open());
        Assert.Null(adapter.Question(id));
        Assert.Contains(await Events(5), e => e.Kind == "question-closed" && e.QuestionId == id);
        AskCommand();
        Assert.Empty(await Open());
    }

    [Fact]
    public async Task Changes_read_in_one_turn_are_not_shown_for_a_request_in_the_next()
    {
        await InTurn();
        Started();
        server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"completed"}}}""");
        await Open();
        var send = adapter.SendAsync(Env("again"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");   // the server names the turn the same again
        await send.WaitAsync(Within);

        AskPatch();

        Assert.Empty(await Open());
    }

    [Fact]
    public async Task An_approval_read_before_turn_start_is_answered_is_kept_for_that_turn_and_dropped_for_another()
    {
        await Negotiated();
        var send = adapter.SendAsync(Env("do it"), default);
        var start = await server.Next();
        Started();
        AskCommand("7");
        AskPatch("8");
        AskCommand("9", Command.Replace("turn_1", "turn_stray").Replace("call_1", "call_stray"));
        Assert.Equal(3, (await Open()).Count);

        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send.WaitAsync(Within);

        Assert.Equal(["call_1", "patch_1"], (await Open()).Select(q => adapter.Question(q)!.ItemId).Order());
    }

    [Fact]
    public async Task Past_the_cap_an_approval_opens_nothing_and_a_user_input_question_beside_one_is_what_it_always_was()
    {
        adapter = new(new CodexClient(server), @"C:\work", capacity: 2);
        await InTurn();
        AskCommand("7");
        AskInput("9");
        AskCommand("10", Command.Replace("call_1", "call_2"));

        var open = await Open();
        Assert.Equal(["call_1", "item_9"], open.Select(q => adapter.Question(q)!.ItemId).Order());
        var input = adapter.Question(open.Single(q => adapter.Question(q)!.ItemId == "item_9"))!;
        Assert.Null(input.Input);
        Assert.Equal(("size", "Size", "Which size?"), (input.Questions[0].Id, input.Questions[0].Header, input.Questions[0].Text));
    }

    [Fact]
    public async Task Past_the_cap_the_changes_an_open_approval_shows_are_kept_so_the_same_changes_written_again_leave_it_open()
    {
        adapter = new(new CodexClient(server), @"C:\work", capacity: 1);
        await InTurn();
        Started();
        AskPatch();
        var id = Assert.Single(await Open());

        server.Say("""{"method":"item/started","params":{"threadId":"thr_1","turnId":"turn_1","startedAtMs":1,"item":{"type":"fileChange","id":"patch_2","status":"inProgress","changes":CHANGES}}}""".Replace("CHANGES", Changes));
        Updated(Changes);

        Assert.Equal(id, Assert.Single(await Open()));
    }

    // Until the next slice an approval has no answer at all. It must not be answered as user input is: that would write a response
    // of the wrong shape to an approval request.
    [Fact]
    public async Task An_approval_is_not_answered_yet_so_an_answer_is_refused_with_nothing_written_and_the_question_still_open()
    {
        await InTurn();
        AskCommand();
        var id = Assert.Single(await Open());

        var result = await adapter.AnswerAsync(id, Env("""{"Run a command: needs the network":"Allow"}""", Verb.Answer, id), default).WaitAsync(Within);

        Assert.Equal((Outcome.Refused, "answer:not-the-questions-answers", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
        Assert.Equal(id, Assert.Single(await Open()));
    }

    [Fact]
    public async Task The_thread_is_started_with_the_approval_policy_and_sandbox_it_was_given_and_with_neither_by_default()
    {
        Assert.Equal("""{"cwd":"C:\\work"}""", (await Negotiated()).GetProperty("params").GetRawText());
        var declared = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Capabilities.Declared;
        Assert.Equal(new Capability(Support.Qualified, "codex:request-user-input-and-command-or-file-change-approval"), declared[Cap.Questions]);
        Assert.Equal(new Capability(Support.Qualified, "codex:request-user-input-one-string-a-question"), declared[Cap.Answer]);   // approvals: next slice
        var asking = new FakeServer();
        var other = new CodexAppServerAdapter(new CodexClient(asking), @"C:\work", approvalPolicy: "untrusted", sandbox: "read-only");
        var negotiate = other.NegotiateAsync(default);
        asking.Reply(await asking.Next(), """{"userAgent":"codex"}""");
        await asking.Next();
        Assert.Equal("""{"cwd":"C:\\work","approvalPolicy":"untrusted","sandbox":"read-only"}""", (await asking.Next()).GetProperty("params").GetRawText());
        _ = negotiate.ContinueWith(_ => { }, TaskScheduler.Default);
    }
}
