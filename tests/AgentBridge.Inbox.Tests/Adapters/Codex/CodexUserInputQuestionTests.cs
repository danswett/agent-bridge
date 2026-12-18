using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;

// #7947, X3 user input (first part): the app-server's own item/tool/requestUserInput request becomes an open question, shown and
// not yet answered. The request's shape is the installed Codex's generated schema (ToolRequestUserInputParams, read Dec 16); the
// server is played in memory, never a live runtime.
public sealed class CodexUserInputQuestionTests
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
        // line said so far has been handled. A fixed 60 ms pause stood here and lost to a loaded runner (two questions still open
        // when one had been settled, on #8152's run).
        public async Task Handled()
        {
            for (var until = DateTime.UtcNow.AddSeconds(5); Volatile.Read(ref asked) <= Volatile.Read(ref said); await Task.Delay(5))
            {
                if (DateTime.UtcNow > until) { throw new TimeoutException($"the client handled {Volatile.Read(ref asked) - 1} of the {Volatile.Read(ref said)} lines said within 5 s"); }
            }
        }
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            while (toClient.Reader.Count > 0) { await Task.Delay(5, ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).RootElement;
        public async Task<bool> Silent() { await Handled(); await Task.Delay(50); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) { Interlocked.Increment(ref said); toClient.Writer.TryWrite(json); }
        public void Reply(JsonElement request, string result) => Say($$"""{"id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
        public void Completed(string turn, string status) => Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"TURN","status":"STATUS"}}}""".Replace("TURN", turn).Replace("STATUS", status));
        public void Close() => toClient.Writer.Complete();
    }
    const string Size = """{"id":"size","header":"Size","question":"Which size should the banner be?","isOther":true,"isSecret":false,"options":[{"label":"Small","description":"Compact banner"},{"label":"Large","description":"Expansive banner"}]}""";
    readonly FakeServer server = new();
    readonly CodexAppServerAdapter adapter;
    public CodexUserInputQuestionTests() => adapter = new(new CodexClient(server), @"C:\work");

    static Envelope Env(string text) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, Verb.Append, MessageClass.Normal, Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
        Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;

    // Negotiated, and one turn open by the name the server gave it.
    async Task InTurn(string turn = "turn_1")
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"TURN"}}""".Replace("TURN", turn));
        await send;
    }
    void Ask(string id = "7", string turn = "turn_1", string thread = "thr_1", string questions = "[" + Size + "]") =>
        server.Say("""{"id":ID,"method":"item/tool/requestUserInput","params":{"threadId":"THREAD","turnId":"TURN","itemId":"item_9","isBlocking":true,"questions":QUESTIONS}}"""
            .Replace("ID", id).Replace("THREAD", thread).Replace("TURN", turn).Replace("QUESTIONS", questions));
    // What is open once the client has handled everything the server has said.
    async Task<IReadOnlySet<Guid>> Open() { await server.Handled(); return (await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions; }
    // A closed stream says no line, so there is nothing to count: wait for the count itself, and return what is there at the end.
    async Task<IReadOnlySet<Guid>> OpenWhen(int count)
    {
        for (var until = DateTime.UtcNow.AddSeconds(5); ; await Task.Delay(5))
        {
            var open = (await adapter.NegotiateAsync(default)).Snapshot.OpenQuestions;
            if (open.Count == count || DateTime.UtcNow > until) { return open; }
        }
    }
    Task<List<RuntimeEvent>> Events(int count) => adapter.SubscribeAsync(0, default).Take(count).ToListAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

    [Fact]
    public async Task The_servers_request_for_user_input_is_an_open_question_with_what_it_asks_and_nothing_is_written_back()
    {
        await InTurn();
        Ask();

        var id = Assert.Single(await Open());
        var question = adapter.Question(id)!;
        Assert.Equal((id, "item_9"), (question.Id, question.ItemId));
        var asked = Assert.Single(question.Questions);
        Assert.Equal(("size", "Size", "Which size should the banner be?", true, false), (asked.Id, asked.Header, asked.Text, asked.Other, asked.Secret));
        Assert.Equal([new CodexOption("Small", "Compact banner"), new CodexOption("Large", "Expansive banner")], asked.Options);
        var raised = (await Events(3))[^1];
        Assert.Equal(("question", id, "turn_1"), (raised.Kind, raised.QuestionId, raised.TurnId));
        // Shown, not answered: no response goes to the server, and an answer is still refused as unsupported.
        Assert.True(await server.Silent());
        var caps = (await adapter.NegotiateAsync(default)).Capabilities;
        Assert.Equal((true, false, false), (caps.Allows(Cap.Questions), caps.Allows(Cap.Answer), caps.Allows(Cap.AnswerResolution)));
    }

    [Fact]
    public async Task Free_text_only_and_secret_questions_are_carried_as_what_they_are()
    {
        await InTurn();
        Ask(questions: """[{"id":"name","header":"Name","question":"What is it called?","options":null},{"id":"key","header":"Key","question":"Paste the key","isSecret":true}]""");

        var question = adapter.Question(Assert.Single(await Open()))!;
        Assert.Equal([("name", false, false), ("key", false, true)], question.Questions.Select(q => (q.Id, q.Other, q.Secret)));
        Assert.All(question.Questions, q => Assert.Null(q.Options));
    }

    [Fact]
    public async Task A_question_closes_with_its_turn_and_the_same_request_never_reopens_it()
    {
        await InTurn();
        Ask();
        var id = Assert.Single(await Open());

        server.Completed("turn_1", "interrupted");

        Assert.Empty(await Open());
        Assert.Null(adapter.Question(id));
        Assert.Contains(await Events(5), e => e.Kind == "question-closed" && e.QuestionId == id);
        Ask();
        Assert.Empty(await Open());
    }

    [Fact]
    public async Task A_request_the_server_settles_itself_closes_only_that_question()
    {
        await InTurn();
        Ask("7");
        Ask("\"req-8\"");
        Assert.Equal(2, (await Open()).Count);

        server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":"req-8"}}""");

        var left = adapter.Question(Assert.Single(await Open()))!;
        server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_other","requestId":7}}""");
        Assert.Equal(left.Id, Assert.Single(await Open()));
        server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":7}}""");
        Assert.Empty(await Open());
        // The turn is still open, and the server says the same request again: settled is settled.
        Ask("7");
        Assert.Empty(await Open());
    }

    public static TheoryData<string, string, string, string> NotOpened => new()
    {
        { "another thread", "turn_1", "thr_other", "[" + Size + "]" },
        { "a turn this adapter did not start", "turn_other", "thr_1", "[" + Size + "]" },
        { "no questions", "turn_1", "thr_1", "[]" },
        { "a question with no id", "turn_1", "thr_1", """[{"header":"Size","question":"Which?"}]""" },
        { "a question with no text", "turn_1", "thr_1", """[{"id":"size","header":"Size","question":""}]""" },
        { "two questions of one id", "turn_1", "thr_1", "[" + Size + "," + Size + "]" },
        { "an option with no label", "turn_1", "thr_1", """[{"id":"size","header":"Size","question":"Which?","options":[{"description":"x"}]}]""" },
        { "questions that are not a list", "turn_1", "thr_1", "{}" },
    };

    [Theory, MemberData(nameof(NotOpened))]
    public async Task What_cannot_be_shown_whole_or_is_not_this_adapters_turn_opens_nothing(string what, string turn, string thread, string questions)
    {
        await InTurn();
        Ask(turn: turn, thread: thread, questions: questions);
        Assert.True((await Open()).Count == 0, what);
    }

    [Fact]
    public async Task Another_server_request_and_a_request_outside_any_turn_open_nothing()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;

        Ask();
        Assert.Empty(await Open());
        // In a turn, a request of another kind is not a question, whatever it carries.
        var send = adapter.SendAsync(Env("plan it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");
        await send;
        server.Say("""{"id":9,"method":"item/commandExecution/requestApproval","params":{"threadId":"thr_1","turnId":"turn_1","itemId":"i","questions":[""" + Size + "]}}");

        Assert.Empty(await Open());
    }

    [Fact]
    public async Task A_question_read_before_turn_start_is_answered_is_kept_for_that_turn_and_dropped_for_another()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate;
        var send = adapter.SendAsync(Env("plan it"), default);
        var start = await server.Next();
        Ask("7", turn: "turn_1");
        Ask("8", turn: "turn_stray");
        Assert.Equal(2, (await Open()).Count);

        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send;

        Assert.Equal("item_9", adapter.Question(Assert.Single(await Open()))!.ItemId);
    }

    [Fact]
    public async Task A_closed_stream_closes_every_open_question()
    {
        await InTurn();
        Ask();
        Assert.Single(await Open());
        server.Close();
        Assert.Empty(await OpenWhen(0));
    }
}