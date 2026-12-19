using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// #7947, X3 user input (second part): an open question is answered by the request's own JSON-RPC response. The response's shape is
// the installed Codex's generated schema (ToolRequestUserInputResponse, read Dec 16); the server is played in memory.
public sealed class CodexUserInputAnswerTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        int said, asked;
        public bool FailWrites;
        public TaskCompletionSource? Hold; // a write waits on it: the response is still being written
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref asked);
            return await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        }
        // The client reads a line, handles it where it stands, then asks for the next: one more ask than lines said means every line
        // said so far has been handled (as in CodexUserInputQuestionTests; a fixed pause loses to a loaded runner).
        public async Task Handled()
        {
            for (var until = DateTime.UtcNow.AddSeconds(5); Volatile.Read(ref asked) <= Volatile.Read(ref said); await Task.Delay(5))
            {
                if (DateTime.UtcNow > until) { throw new TimeoutException("the client did not handle every line said within 5 s"); }
            }
        }
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (FailWrites) { throw new IOException("write failed"); }
            if (Hold is { } hold) { await hold.Task; }
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<string> NextLine() => await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        public async Task<JsonElement> Next() => JsonDocument.Parse(await NextLine()).RootElement;
        public async Task<bool> Silent() { await Handled(); await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) { Interlocked.Increment(ref said); toClient.Writer.TryWrite(json); }
        public void Reply(JsonElement request, string result) => Say($$"""{"id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Close() => toClient.Writer.Complete();
    }
    const string Size = """{"id":"size","header":"Size","question":"Which size?","isOther":false,"isSecret":false,"options":[{"label":"Small","description":"Compact"},{"label":"Large","description":"Roomy"}]}""";
    const string Colour = """{"id":"colour","header":"Colour","question":"Which colour?","isOther":true,"isSecret":false,"options":[{"label":"Red","description":"Warm"}]}""";
    const string Name = """{"id":"name","header":"Name","question":"What is it called?","options":null}""";
    const string Key = """{"id":"key","header":"Key","question":"Paste the key","isSecret":true}""";
    readonly FakeServer server = new();
    readonly CodexAppServerAdapter adapter;
    public CodexUserInputAnswerTests() => adapter = new(new CodexClient(server), @"C:\work");

    static Envelope Env(string text) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    static Envelope Answer(Guid question, string payload, OriginKind origin = OriginKind.Person, Guid? op = null) => Encoding.UTF8.GetBytes(payload) is var bytes ? Envelope.Create(new(1, op ?? Guid.NewGuid(), "acct",
        new("ls", AddressMode.Exact, Guid.NewGuid()), Guid.Empty, 1, 1, Verb.Answer, MessageClass.Normal, Schedule.NextEligibleBoundary, "turn_1", 0, question, "application/json", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(origin, "pc", null)) : null!;

    // Negotiated, a turn open, and the server asking: the open question's id.
    async Task<Guid> Asked(string questions = "[" + Size + "]", string id = "7")
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");
        await send;
        server.Say("""{"id":ID,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","isBlocking":true,"questions":QUESTIONS}}""".Replace("ID", id).Replace("QUESTIONS", questions));
        await server.Handled();
        return Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }
    void Resolved(string id = "7") => server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":ID}}""".Replace("ID", id));
    Task<List<RuntimeEvent>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task An_offered_label_is_written_as_the_requests_own_response_and_resolves_when_the_server_says_so()
    {
        var question = await Asked();
        var envelope = Answer(question, """{"size":"Large"}""");

        var result = await adapter.AnswerAsync(question, envelope, default);

        Assert.Equal((Outcome.Answered, S.ProviderAdmitted), (result.Outcome, result.State));
        // Exactly the response the schema names, to the server's own request id, with no "jsonrpc" member, on one line.
        Assert.Equal("""{"id":7,"result":{"answers":{"size":{"answers":["Large"]}}}}""", await server.NextLine());
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        Assert.Equal(S.ProviderAdmitted, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);

        Resolved();
        await server.Handled();

        Assert.Equal((Outcome.Evidence, S.AnswerResolved), (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)) is var q ? (q.Outcome, q.State) : default);
        var events = await Events(5);
        Assert.Equal(["question", "question-answered", "question-resolved"], events.Skip(2).Select(e => e.Kind));
        Assert.All(events.Skip(3), e => Assert.Equal((question, envelope.Fields.OperationId), (e.QuestionId, e.OperationId)));
    }

    [Fact]
    public async Task Several_questions_are_answered_together_with_words_of_the_persons_own_where_a_question_takes_them()
    {
        var question = await Asked("[" + Size + "," + Colour + "," + Name + "]", "\"req-3\"");

        var result = await adapter.AnswerAsync(question, Answer(question, """{"name":"Ban \"ner\"\n2","colour":"teal","size":"Small"}"""), default);

        Assert.Equal(Outcome.Answered, result.Outcome);
        Assert.Equal("""{"id":"req-3","result":{"answers":{"size":{"answers":["Small"]},"colour":{"answers":["teal"]},"name":{"answers":["Ban \u0022ner\u0022\n2"]}}}}""", await server.NextLine());
    }

    public static TheoryData<string, string, string> Refused => new()
    {
        { "words where only the offered labels are taken", "[" + Size + "]", """{"size":"Medium"}""" },
        { "a question left out", "[" + Size + "," + Colour + "]", """{"size":"Small"}""" },
        { "a question the request did not ask", "[" + Size + "]", """{"size":"Small","extra":"x"}""" },
        { "another question in place of one asked", "[" + Size + "," + Colour + "]", """{"size":"Small","other":"x"}""" },
        { "an answer that is not a string", "[" + Size + "]", """{"size":["Small"]}""" },
        { "blank words", "[" + Name + "]", """{"name":"   "}""" },
        { "an empty answer", "[" + Name + "]", """{"name":""}""" },
        { "a payload that is not an object", "[" + Size + "]", "\"Small\"" },
        { "a payload that is not JSON", "[" + Size + "]", "Small" },
    };

    [Theory, MemberData(nameof(Refused))]
    public async Task What_does_not_answer_exactly_the_requests_questions_is_refused_with_nothing_written_and_the_question_still_open(string what, string questions, string payload)
    {
        var question = await Asked(questions);

        var result = await adapter.AnswerAsync(question, Answer(question, payload), default);

        Assert.True((result.Outcome, result.Reason, result.ProvenNoEffect) == (Outcome.Refused, "answer:not-the-questions-answers", true), what);
        Assert.True(await server.Silent());
        Assert.Equal(question, Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions));
    }

    // Rulings, Dec 16 (15:45, 15:59): a secret answer is not carried as ordinary text, and a headless session has no prompt of its
    // own, so the request is still settled: the secret question goes back with no answer and the session is told it was skipped.
    [Fact]
    public async Task A_secret_question_goes_back_with_no_answer_beside_the_others_and_is_said_to_be_skipped()
    {
        var question = await Asked("[" + Size + "," + Key + "]");
        var envelope = Answer(question, """{"size":"Small"}""");

        var result = await adapter.AnswerAsync(question, envelope, default);

        Assert.Equal(Outcome.Answered, result.Outcome);
        Assert.Equal("""{"id":7,"result":{"answers":{"size":{"answers":["Small"]},"key":{"answers":[]}}}}""", await server.NextLine());
        Assert.Contains(await Events(5), e => e.Kind == "question-secret-skipped" && e.QuestionId == question && e.OperationId == envelope.Fields.OperationId);
    }

    [Fact]
    public async Task An_answer_that_gives_the_secret_is_refused_and_no_word_of_it_is_written()
    {
        var question = await Asked("[" + Size + "," + Key + "]");

        var result = await adapter.AnswerAsync(question, Answer(question, """{"size":"Small","key":"hunter2"}"""), default);

        Assert.Equal((Outcome.Refused, "answer:not-the-questions-answers", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
        Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
    }

    [Fact]
    public async Task A_request_of_nothing_but_secrets_is_settled_at_once_with_no_answers_and_never_opened()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");
        await send;

        server.Say("""{"id":7,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","isBlocking":true,"questions":[""" + Key + "]}}");

        Assert.Equal("""{"id":7,"result":{"answers":{"key":{"answers":[]}}}}""", await server.NextLine());
        Assert.Empty((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);
        var events = await Events(3);
        Assert.Equal("question-secret-skipped", events[^1].Kind);
        Assert.DoesNotContain(events, e => e.Kind == "question");
        // Said again by the server, it is not settled twice.
        server.Say("""{"id":7,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","isBlocking":true,"questions":[""" + Key + "]}}");
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task Only_a_person_answers_and_only_the_question_that_is_open_in_the_open_turn()
    {
        var question = await Asked();

        var agent = await adapter.AnswerAsync(question, Answer(question, """{"size":"Small"}""", OriginKind.Agent), default);
        var other = Guid.NewGuid();
        var unknown = await adapter.AnswerAsync(other, Answer(other, """{"size":"Small"}"""), default);
        var mismatched = await adapter.AnswerAsync(question, Answer(other, """{"size":"Small"}"""), default);

        Assert.Equal((Outcome.Refused, "answer-requires-person"), (agent.Outcome, agent.Reason));
        Assert.Equal((Outcome.Stale, "stale:question"), (unknown.Outcome, unknown.Reason));
        Assert.Equal((Outcome.Stale, "stale:question"), (mismatched.Outcome, mismatched.Reason));
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task One_answer_reaches_a_request_a_retry_shares_it_and_a_second_answer_is_stale()
    {
        var question = await Asked();
        var op = Guid.NewGuid();
        var first = Answer(question, """{"size":"Small"}""", op: op);

        var written = await adapter.AnswerAsync(question, first, default);
        var retried = await adapter.AnswerAsync(question, first, default);
        var conflicting = await adapter.AnswerAsync(question, Answer(question, """{"size":"Large"}""", op: op), default);
        var second = await adapter.AnswerAsync(question, Answer(question, """{"size":"Large"}"""), default);

        Assert.Equal((Outcome.Answered, Outcome.Answered), (written.Outcome, retried.Outcome));
        Assert.Equal((Outcome.Refused, "identity-conflict"), (conflicting.Outcome, conflicting.Reason));
        Assert.Equal((Outcome.Stale, "stale:question"), (second.Outcome, second.Reason));
        Assert.Contains("\"Small\"", await server.NextLine());
        Assert.True(await server.Silent());
    }

    [Fact]
    public async Task A_response_that_could_not_be_written_is_unknown_never_answered_and_is_not_written_again()
    {
        var question = await Asked();
        var envelope = Answer(question, """{"size":"Small"}""");
        server.FailWrites = true;

        var result = await adapter.AnswerAsync(question, envelope, default);
        server.FailWrites = false;
        var again = await adapter.AnswerAsync(question, envelope, default);

        Assert.Equal((Outcome.Unknown, Outcome.Unknown), (result.Outcome, again.Outcome));
        Assert.Equal(Outcome.Unknown, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).Outcome);
        Assert.True(await server.Silent());
        Assert.Contains(await Events(4), e => e.Kind == "question-unknown" && e.QuestionId == question);
        // The server's resolved notice for a request whose response was never written resolves nothing.
        Resolved();
        await server.Handled();
        Assert.NotEqual(S.AnswerResolved, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);
    }

    // Read before turn/start is answered, the question's turn is not yet known to be this adapter's: not answerable until it is.
    [Fact]
    public async Task A_question_read_before_its_turn_is_confirmed_is_not_answered_until_then()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        var start = await server.Next();
        server.Say("""{"id":7,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","isBlocking":true,"questions":[""" + Size + "]}}");
        await server.Handled();
        var question = Assert.Single((await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions);

        var early = await adapter.AnswerAsync(question, Answer(question, """{"size":"Small"}"""), default);

        Assert.Equal((Outcome.Stale, "stale:turn", true), (early.Outcome, early.Reason, early.ProvenNoEffect));
        Assert.True(await server.Silent());
        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send;
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(question, Answer(question, """{"size":"Small"}"""), default)).Outcome);
    }

    async Task<(Task<AdapterResult> Send, JsonElement Start)> Starting()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        return (send, await server.Next());
    }
    const string SecretOnly = """{"id":7,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"item_9","isBlocking":true,"questions":[""" + Key + "]}}";

    // Nothing but secrets, read before turn/start names its turn: nothing is written until the turn is known to be this adapter's.
    [Fact]
    public async Task A_request_of_nothing_but_secrets_read_before_its_turn_is_confirmed_is_settled_only_once_it_is()
    {
        var (send, start) = await Starting();
        server.Say(SecretOnly);

        Assert.True(await server.Silent());
        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send;

        Assert.Equal("""{"id":7,"result":{"answers":{"key":{"answers":[]}}}}""", await server.NextLine());
        Assert.Equal("question-secret-skipped", (await Events(3))[^1].Kind);
    }
    // Settled by the server, or its turn over, before turn/start names the turn: there is nothing left to settle, so nothing is written.
    [Theory]
    [InlineData("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":7}}""")]
    [InlineData("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}""")]
    public async Task A_request_of_nothing_but_secrets_settled_or_ended_before_its_turn_is_confirmed_is_never_written(string between)
    {
        var (send, start) = await Starting();
        server.Say(SecretOnly); server.Say(between);
        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send;
        Assert.True(await server.Silent());
    }
    // Resolved while its response is still being written, and its turn over before the write returns: still resolved by that notice.
    [Fact]
    public async Task An_answer_resolved_before_its_write_returns_is_resolved_even_if_its_turn_ends_first()
    {
        var question = await Asked();
        var envelope = Answer(question, """{"size":"Small"}""");
        server.Hold = new();
        var answered = adapter.AnswerAsync(question, envelope, default);
        Resolved(); server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"completed"}}}""");
        await server.Handled(); server.Hold.SetResult();
        Assert.Equal(Outcome.Answered, (await answered).Outcome);
        Assert.Equal(S.AnswerResolved, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);
    }

    [Fact]
    public async Task A_request_of_nothing_but_secrets_for_a_turn_that_is_not_this_adapters_is_never_answered()
    {
        var (send, start) = await Starting();
        server.Say(SecretOnly);
        await server.Handled();

        server.Reply(start, """{"turn":{"id":"turn_2"}}""");
        await send;

        Assert.True(await server.Silent());
        Assert.DoesNotContain(await Events(2), e => e.Kind == "question-secret-skipped");
    }

    [Fact]
    public async Task A_request_of_nothing_but_secrets_whose_response_could_not_be_written_is_unknown()
    {
        var (send, start) = await Starting();
        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send;
        server.FailWrites = true;

        server.Say(SecretOnly);

        var events = await Events(4);
        Assert.Equal(["question-secret-skipped", "question-unknown"], events.Skip(2).Select(e => e.Kind));
        Assert.Equal(events[2].QuestionId, events[3].QuestionId);
    }

    // Answers and sends share one operation id space: an id taken by an answer is not a send's.
    [Fact]
    public async Task An_operation_id_used_by_an_answer_is_refused_as_a_send_and_nothing_is_written()
    {
        var question = await Asked();
        var op = Guid.NewGuid();
        Assert.Equal(Outcome.Answered, (await adapter.AnswerAsync(question, Answer(question, """{"size":"Small"}""", op: op), default)).Outcome);
        await server.NextLine();

        var bytes = Encoding.UTF8.GetBytes("plan it");
        var send = Envelope.Create(new(1, op, "acct", new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal,
            Schedule.NextTurn, null, null, null, "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null),
            new(OriginKind.Person, "pc", null));
        var result = await adapter.SendAsync(send, default);

        Assert.Equal((Outcome.Refused, "identity-conflict"), (result.Outcome, result.Reason));
        Assert.True(await server.Silent());
    }

    // The resolved notice correlates by request id within the answered request's turn; once that turn is over the id resolves nothing.
    [Fact]
    public async Task A_resolved_notice_after_the_answered_requests_turn_is_over_resolves_nothing()
    {
        var question = await Asked();
        var envelope = Answer(question, """{"size":"Small"}""");
        await adapter.AnswerAsync(question, envelope, default);
        await server.NextLine();
        server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"completed"}}}""");

        Resolved();
        await server.Handled();

        Assert.NotEqual(S.AnswerResolved, (await adapter.QueryOutcomeAsync(envelope.Fields.OperationId, default)).State);
    }
    [Fact]
    public async Task A_question_whose_turn_is_over_or_whose_stream_closed_is_stale_and_nothing_is_written()
    {
        var question = await Asked();
        server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}""");
        await server.Handled();

        var result = await adapter.AnswerAsync(question, Answer(question, """{"size":"Small"}"""), default);

        Assert.Equal((Outcome.Stale, "stale:question", true), (result.Outcome, result.Reason, result.ProvenNoEffect));
        Assert.True(await server.Silent());
    }
}