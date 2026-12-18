using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// X6 approvals, second part: a person's Allow or Deny is written as the approval request's own response, { "decision": "accept" } or
// { "decision": "decline" } (CommandExecutionRequestApprovalResponse, FileChangeRequestApprovalResponse: the installed Codex's
// generated schema, cli 0.178.0, read Dec 16). No other decision is ever written. Not seen live: the server is played in memory.
public sealed class CodexApprovalAnswerTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        // While set, a write waits on it holding the client's line, so a later write waits behind it.
        public TaskCompletionSource? Hold;
        int said, asked;
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref asked);
            return await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        }
        // As CodexUserInputQuestionTests' server (#8376): one more ask than lines said means every line said has been handled.
        public async Task Handled()
        {
            for (var until = DateTime.UtcNow + Within; Volatile.Read(ref asked) <= Volatile.Read(ref said); await Task.Delay(5))
            {
                if (DateTime.UtcNow > until) { throw new TimeoutException($"the client handled {Volatile.Read(ref asked) - 1} of the {Volatile.Read(ref said)} lines said"); }
            }
        }
        public void Close() => toClient.Writer.Complete();
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (Hold is { } hold) { await hold.Task.WaitAsync(Within, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<string> NextLine() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(Within);
        public async Task<JsonElement> Next() => JsonDocument.Parse(await NextLine()).RootElement;
        public async Task<bool> Silent() { await Task.Delay(80); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) { Interlocked.Increment(ref said); toClient.Writer.TryWrite(json); }
        public void Reply(JsonElement request, string result) => Say($$"""{"id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
    }
    static readonly TimeSpan Within = TimeSpan.FromSeconds(5);
    const string Run = "Run a command: needs the network", Change = "Change files";
    const string Command = """{"threadId":"thr_1","turnId":"turn_1","itemId":"call_1","startedAtMs":1,"command":"git push","cwd":"C:\\work","reason":"needs the network"}""";
    const string Patch = """{"threadId":"thr_1","turnId":"turn_1","itemId":"patch_1","startedAtMs":2}""";
    const string Size = """{"id":"size","header":"Size","question":"Which size?","options":[{"label":"Small","description":"Compact"},{"label":"Large","description":"Roomy"}]}""";
    readonly FakeServer server = new();
    readonly CodexAppServerAdapter adapter;
    public CodexApprovalAnswerTests() => adapter = new(new CodexClient(server), @"C:\work");

    static Envelope Env(string text, Guid? question = null, OriginKind origin = OriginKind.Person, Guid? op = null) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, question is null ? Verb.Append : Verb.Answer, MessageClass.Normal, Schedule.NextTurn, question is null ? null : "turn_1", question is null ? null : 0, question,
        "application/json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(origin, "pc", null)) : null!;
    static string Said(string text, string answer) => "{" + JsonSerializer.Serialize(text) + ":" + JsonSerializer.Serialize(answer) + "}";

    async Task<IReadOnlySet<Guid>> OpenWhen(int count)
    {
        for (var tries = 0; tries < 100 && (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions.Count != count; tries++) { await Task.Delay(20); }
        return (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions;
    }
    // Negotiated, a turn open, and the server asking to approve a command (request 7) or a file change (request 8): the open question.
    async Task<Guid> Asked(bool patch = false)
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate.WaitAsync(Within);
        var send = adapter.SendAsync(Env("do it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");
        await send.WaitAsync(Within);
        if (patch) { server.Say("""{"method":"item/started","params":{"threadId":"thr_1","turnId":"turn_1","startedAtMs":1,"item":{"type":"fileChange","id":"patch_1","status":"inProgress","changes":[{"path":"a.txt","kind":{"type":"add"},"diff":"new"}]}}}"""); }
        server.Say(patch ? """{"id":8,"method":"item/fileChange/requestApproval","params":""" + Patch + "}" : """{"id":7,"method":"item/commandExecution/requestApproval","params":""" + Command + "}");
        return Assert.Single(await OpenWhen(1));
    }
    void Resolved(int id) => server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":ID}}""".Replace("ID", id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    [Theory]
    [InlineData(false, "Allow", """{"id":7,"result":{"decision":"accept"}}""")]
    [InlineData(false, "Deny", """{"id":7,"result":{"decision":"decline"}}""")]
    [InlineData(true, "Allow", """{"id":8,"result":{"decision":"accept"}}""")]
    [InlineData(true, "Deny", """{"id":8,"result":{"decision":"decline"}}""")]
    public async Task A_persons_Allow_or_Deny_is_written_as_the_requests_own_plain_decision_and_resolves_when_the_server_says_so(bool patch, string answer, string line)
    {
        var question = await Asked(patch);
        var envelope = Env(Said(patch ? Change : Run, answer), question);

        var result = await adapter.AnswerAsync(question, envelope, default).WaitAsync(Within);

        Assert.Equal((Outcome.Answered, S.ProviderAdmitted, patch ? "patch_1" : "call_1"), (result.Outcome, result.State, result.NativeId));
        Assert.Equal(line, await server.NextLine());
        Assert.Empty(await OpenWhen(0));
        Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);

        Resolved(patch ? 8 : 7);

        for (var tries = 0; tries < 100 && (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State != S.AnswerResolved; tries++) { await Task.Delay(20); }
        Assert.Equal(S.AnswerResolved, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);
        Assert.True(await server.Silent());   // one line, once
    }

    // Every decision the schema has beyond accept and decline, as a person's payload might try to say it, and every other shape.
    [Theory]
    [InlineData("""{"Run a command: needs the network":"acceptForSession"}""")]
    [InlineData("""{"Run a command: needs the network":"cancel"}""")]
    [InlineData("""{"Run a command: needs the network":"accept"}""")]
    [InlineData("""{"Run a command: needs the network":"decline"}""")]
    [InlineData("""{"Run a command: needs the network":"allow"}""")]
    [InlineData("""{"Run a command: needs the network":"Allow for session"}""")]
    [InlineData("""{"Run a command: needs the network":{"acceptWithExecpolicyAmendment":{"execpolicy_amendment":["git","push"]}}}""")]
    [InlineData("""{"Run a command: needs the network":["Allow"]}""")]
    [InlineData("""{"Run a command: needs the network":"Allow","decision":"acceptForSession"}""")]
    [InlineData("""{"Run a command: needs the network":"Allow","Run a command: needs the network":"Deny"}""")]
    [InlineData("""{"decision":"cancel"}""")]
    [InlineData("""{"Run a command":"Allow"}""")]
    [InlineData("""{}""")]
    [InlineData("\"Allow\"")]
    [InlineData("Allow")]
    public async Task Any_other_answer_is_refused_with_nothing_written_and_the_question_still_open_so_no_session_grant_or_abort_is_ever_written(string payload)
    {
        var question = await Asked();

        var result = await adapter.AnswerAsync(question, Env(payload, question), default).WaitAsync(Within);

        Assert.Equal((Outcome.Refused, "answer:not-the-questions-answers", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
        Assert.Equal(question, Assert.Single(await OpenWhen(1)));
        // Still a person's to decide, and what is then written is the plain decline and nothing the refused payload said.
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(question, Env(Said(Run, "Deny"), question), default).WaitAsync(Within)).Outcome);
        Assert.Equal("""{"id":7,"result":{"decision":"decline"}}""", await server.NextLine());
        Assert.True(await server.Silent());
    }

    [Theory]
    [InlineData(OriginKind.Agent)]
    [InlineData(OriginKind.Host)]
    [InlineData(OriginKind.Script)]
    public async Task Only_a_person_answers_an_approval(OriginKind origin)
    {
        var question = await Asked();

        var result = await adapter.AnswerAsync(question, Env(Said(Run, "Allow"), question, origin), default).WaitAsync(Within);

        Assert.Equal((Outcome.Refused, "answer-requires-person", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
        Assert.Equal(question, Assert.Single(await OpenWhen(1)));
    }

    [Fact]
    public async Task A_retry_shares_the_one_written_answer_and_another_answer_to_the_same_request_is_a_conflict_or_stale()
    {
        var question = await Asked();
        var envelope = Env(Said(Run, "Allow"), question);

        var first = await adapter.AnswerAsync(question, envelope, default).WaitAsync(Within);
        var again = await adapter.AnswerAsync(question, envelope, default).WaitAsync(Within);
        var changed = await adapter.AnswerAsync(question, Env(Said(Run, "Deny"), question, op: envelope.Fields.OperationId), default).WaitAsync(Within);
        var second = await adapter.AnswerAsync(question, Env(Said(Run, "Deny"), question), default).WaitAsync(Within);

        Assert.Equal((Outcome.Answered, Outcome.Answered), (first.Outcome, again.Outcome));
        Assert.Equal((Outcome.Refused, "identity-conflict"), (changed.Outcome, changed.Reason));
        Assert.Equal((Outcome.Stale, "stale:question", true), (second.Outcome, second.Reason, second.ProvenNoEffect));
        Assert.Equal("""{"id":7,"result":{"decision":"accept"}}""", await server.NextLine());
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task An_answer_after_the_server_settled_the_request_is_stale_and_writes_nothing()
    {
        var question = await Asked();
        Resolved(7);
        await OpenWhen(0);

        var result = await adapter.AnswerAsync(question, Env(Said(Run, "Allow"), question), default).WaitAsync(Within);

        Assert.Equal((Outcome.Stale, "stale:question", true, S.RejectedStale), (result.Outcome, result.Reason, result.ProvenNoEffect, result.State));
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task An_Allow_still_waiting_to_be_written_when_the_server_settles_its_request_is_not_written_and_not_credited()
    {
        var question = await Asked();
        server.Say("""{"id":9,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","questions":[""" + Size + "]}}");
        var input = (await OpenWhen(2)).Single(q => q != question);
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = adapter.AnswerAsync(input, Env("""{"size":"Large"}""", input), default);      // holds the line
        var late = Env(Said(Run, "Allow"), question);
        var waiting = adapter.AnswerAsync(question, late, default);                                // waits behind it

        Resolved(7);
        await server.Handled();   // read by the adapter while the Allow still waits
        server.Hold.SetResult();

        Assert.Equal(Outcome.Answered, (await held.WaitAsync(Within)).Outcome);
        var result = await waiting.WaitAsync(Within);
        Assert.Equal((Outcome.Stale, "stale:question-settled", true, S.RejectedStale), (result.Outcome, result.Reason, result.ProvenNoEffect, result.State));
        // The user-input answer beside it went out exactly as it always has, and the Allow never did.
        Assert.Equal("""{"id":9,"result":{"answers":{"size":{"answers":["Large"]}}}}""", await server.NextLine());
        Assert.True(await server.Silent());
        Assert.NotEqual(S.AnswerResolved, (await adapter.QueryOutcomeAsync(late.Fields.OperationId, default)).State);
    }

    // Review of #8233 (P1): a claimed answer has left the open questions, so a patch that changed behind a held write was not seen
    // and the Allow went out for changes the person was never shown. An answer to a file change is held to the changes it was given
    // for until the moment it is written; neither decision is written for another patch.
    [Theory]
    [InlineData("Allow")]
    [InlineData("Deny")]
    public async Task An_answer_still_waiting_to_be_written_when_its_patch_changes_is_not_written_and_not_credited(string answer)
    {
        var question = await Asked(patch: true);
        server.Say("""{"id":9,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","questions":[""" + Size + "]}}");
        var input = (await OpenWhen(2)).Single(q => q != question);
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = adapter.AnswerAsync(input, Env("""{"size":"Large"}""", input), default);      // holds the line
        var late = Env(Said(Change, answer), question);
        var waiting = adapter.AnswerAsync(question, late, default);                                // waits behind it

        server.Say("""{"method":"item/fileChange/patchUpdated","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"patch_1","changes":[{"path":"b.txt","kind":{"type":"delete"},"diff":"gone"}]}}""");
        await server.Handled();   // read by the adapter while the answer still waits
        server.Hold.SetResult();

        Assert.Equal(Outcome.Answered, (await held.WaitAsync(Within)).Outcome);
        var result = await waiting.WaitAsync(Within);
        Assert.Equal((Outcome.Stale, "stale:question-changed", true, S.RejectedStale), (result.Outcome, result.Reason, result.ProvenNoEffect, result.State));
        Assert.Equal("""{"id":9,"result":{"answers":{"size":{"answers":["Large"]}}}}""", await server.NextLine());
        Assert.True(await server.Silent());   // nothing for request 8: not the accept, not the decline
        Assert.NotEqual(S.AnswerResolved, (await adapter.QueryOutcomeAsync(late.Fields.OperationId, default)).State);
        // A retry of the same operation shares that outcome and still writes nothing.
        Assert.Equal("stale:question-changed", (await adapter.AnswerAsync(question, late, default).WaitAsync(Within)).Reason);
        Assert.True(await server.Silent());
    }

    // Review of #8233 (P3): the turn ends, or the stream closes, while a claimed answer still waits for the line. Its request is the
    // runtime's to settle, and its id may be used again by a later turn: nothing is written to it, neither decision.
    [Theory]
    [InlineData(false, "Allow")]
    [InlineData(false, "Deny")]
    [InlineData(true, "Allow")]
    public async Task An_answer_still_waiting_to_be_written_when_its_turn_ends_or_the_stream_closes_is_not_written(bool closes, string answer)
    {
        var question = await Asked();
        server.Say("""{"id":9,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","questions":[""" + Size + "]}}");
        var input = (await OpenWhen(2)).Single(q => q != question);
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = adapter.AnswerAsync(input, Env("""{"size":"Large"}""", input), default);      // holds the line
        var late = Env(Said(Run, answer), question);
        var waiting = adapter.AnswerAsync(question, late, default);                                // waits behind it

        if (closes) { server.Close(); await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "unknown").AsTask().WaitAsync(Within); }
        else { server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}"""); await server.Handled(); }
        server.Hold.SetResult();

        Assert.Equal(Outcome.Answered, (await held.WaitAsync(Within)).Outcome);   // already on the line when the turn ended
        var result = await waiting.WaitAsync(Within);
        Assert.Equal((Outcome.Stale, "stale:question-settled", true, S.RejectedStale), (result.Outcome, result.Reason, result.ProvenNoEffect, result.State));
        Assert.Equal("""{"id":9,"result":{"answers":{"size":{"answers":["Large"]}}}}""", await server.NextLine());
        Assert.True(await server.Silent());   // nothing for request 7
        Assert.NotEqual(S.AnswerResolved, (await adapter.QueryOutcomeAsync(late.Fields.OperationId, default)).State);
    }

    // The same changes written again are not a change: the waiting Allow is for exactly what the person was shown, and goes out.
    [Fact]
    public async Task An_Allow_waiting_to_be_written_goes_out_when_the_same_patch_is_written_again()
    {
        var question = await Asked(patch: true);
        server.Say("""{"id":9,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","questions":[""" + Size + "]}}");
        var input = (await OpenWhen(2)).Single(q => q != question);
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = adapter.AnswerAsync(input, Env("""{"size":"Large"}""", input), default);
        var waiting = adapter.AnswerAsync(question, Env(Said(Change, "Allow"), question), default);

        server.Say("""{"method":"item/fileChange/patchUpdated","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"patch_1","changes":[{"path":"a.txt","kind":{"type":"add"},"diff":"new"}]}}""");
        // Another item's patch is not this one's either.
        server.Say("""{"method":"item/fileChange/patchUpdated","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"patch_2","changes":[{"path":"c.txt","kind":{"type":"add"},"diff":"other"}]}}""");
        await server.Handled();
        server.Hold.SetResult();

        Assert.Equal(Outcome.Answered, (await held.WaitAsync(Within)).Outcome);
        Assert.Equal(Outcome.Answered, (await waiting.WaitAsync(Within)).Outcome);
        Assert.Equal("""{"id":9,"result":{"answers":{"size":{"answers":["Large"]}}}}""", await server.NextLine());
        Assert.Equal("""{"id":8,"result":{"decision":"accept"}}""", await server.NextLine());
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task An_approval_and_a_user_input_question_open_together_are_each_answered_in_their_own_shape()
    {
        var question = await Asked();
        server.Say("""{"id":9,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","questions":[""" + Size + "]}}");
        var input = (await OpenWhen(2)).Single(q => q != question);

        // A user-input question that happens to offer no Allow is not an approval, and an approval is not answered by an option of its neighbour's.
        Assert.Equal(Outcome.Refused, (await adapter.AnswerAsync(input, Env("""{"size":"Allow"}""", input), default).WaitAsync(Within)).Outcome);
        Assert.Equal(Outcome.Refused, (await adapter.AnswerAsync(question, Env(Said(Run, "Large"), question), default).WaitAsync(Within)).Outcome);
        Assert.True(await server.Silent());
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(input, Env("""{"size":"Small"}""", input), default).WaitAsync(Within)).Outcome);
        Assert.Equal("""{"id":9,"result":{"answers":{"size":{"answers":["Small"]}}}}""", await server.NextLine());
        Assert.Equal(question, Assert.Single(await OpenWhen(1)));
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(question, Env(Said(Run, "Deny"), question), default).WaitAsync(Within)).Outcome);
        Assert.Equal("""{"id":7,"result":{"decision":"decline"}}""", await server.NextLine());
    }

    [Fact]
    public async Task An_answer_once_the_turn_is_over_is_stale_and_the_capabilities_name_what_is_answered()
    {
        var question = await Asked();
        var declared = (await adapter.NegotiateAsync(default).WaitAsync(Within)).Capabilities.Declared;
        Assert.Equal(new Capability(Support.Qualified, "codex:request-user-input-one-string-a-question;approval-allow-or-deny-one-call"), declared[Cap.Answer]);
        Assert.Equal(new Capability(Support.Qualified, "codex:server-request-resolved"), declared[Cap.AnswerResolution]);
        server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}""");
        await OpenWhen(0);

        var result = await adapter.AnswerAsync(question, Env(Said(Run, "Allow"), question), default).WaitAsync(Within);

        Assert.Equal((Outcome.Stale, "stale:question", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
    }
}
