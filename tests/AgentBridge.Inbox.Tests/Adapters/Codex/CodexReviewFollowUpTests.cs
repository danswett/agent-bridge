using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Inbox.Adapters.Codex;
using AgentBridge.Inbox.Adapters.Copilot;
using AgentBridge.Inbox.Contract;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// The findings of the two-family reads of #8051, #8055 and #8062 (Dec 16), each first shown failing here. The server is played in memory.
public sealed class CodexReviewFollowUpTests
{
    sealed class FakeServer : IAcpLines
    {
        readonly Channel<string> toClient = Channel.CreateUnbounded<string>(), fromClient = Channel.CreateUnbounded<string>();
        // While set, a write waits on it holding the client's line, so a later write waits behind it.
        public TaskCompletionSource? Hold;
        public async ValueTask<string?> ReadLineAsync(CancellationToken ct) => await toClient.Reader.WaitToReadAsync(ct) ? await toClient.Reader.ReadAsync(ct) : null;
        public async ValueTask WriteLineAsync(string line, CancellationToken ct)
        {
            if (Hold is { } hold) { await hold.Task.WaitAsync(TimeSpan.FromSeconds(5), ct); }
            await fromClient.Writer.WriteAsync(line, ct);
        }
        public async Task<JsonElement> Next() => JsonDocument.Parse(await fromClient.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5))).RootElement;
        public async Task<bool> Silent() { await Task.Delay(80); return !fromClient.Reader.TryPeek(out _); }
        public void Say(string json) => toClient.Writer.TryWrite(json);
        public void Reply(JsonElement request, string result) => Say($$"""{"id":{{request.GetProperty("id").GetInt64()}},"result":""" + result + "}");
    }
    const string Size = """{"id":"size","header":"Size","question":"Which size?","options":[{"label":"Small","description":"Compact"},{"label":"Large","description":"Roomy"}]}""";
    const string Key = """{"id":"key","header":"Key","question":"Paste the key","isSecret":true}""";
    static readonly TimeSpan Within = TimeSpan.FromSeconds(5);
    readonly FakeServer server = new();
    readonly CodexAppServerAdapter adapter;
    public CodexReviewFollowUpTests() => adapter = new(new CodexClient(server), @"C:\work");

    static Envelope Env(Verb verb, string text, Guid? question = null) => Encoding.UTF8.GetBytes(text) is var bytes ? Envelope.Create(new(1, Guid.NewGuid(), "acct",
        new("ls", AddressMode.SuccessorAllowed, null), Guid.Empty, 1, 1, verb, MessageClass.Normal, Schedule.NextTurn, question is null ? null : "turn_1", question is null ? null : 0, question,
        "text/plain", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), bytes, DateTimeOffset.UtcNow, null, "corr", null, null), new(OriginKind.Person, "pc", null)) : null!;
    void Ask(string id, string questions, string turn = "turn_1") => server.Say(
        """{"id":ID,"method":"item/tool/requestUserInput","params":{"threadId":"thr_1","turnId":"TURN","itemId":"item_ID","isBlocking":true,"questions":QUESTIONS}}"""
            .Replace("ID", id).Replace("TURN", turn).Replace("QUESTIONS", questions));
    async Task<IReadOnlySet<Guid>> Open() => (await adapter.NegotiateAsync(default).WaitAsync(Within)).Snapshot.OpenQuestions;
    async Task<IReadOnlySet<Guid>> OpenWhen(int count)
    {
        for (var tries = 0; tries < 100 && (await Open()).Count != count; tries++) { await Task.Delay(20); }
        return await Open();
    }
    async Task Negotiated()
    {
        var negotiate = adapter.NegotiateAsync(default);
        server.Reply(await server.Next(), """{"userAgent":"codex"}""");
        await server.Next();
        server.Reply(await server.Next(), """{"thread":{"id":"thr_1"}}""");
        await negotiate.WaitAsync(Within);
    }
    async Task InATurn()
    {
        await Negotiated();
        var send = adapter.SendAsync(Env(Verb.Append, "plan it"), default);
        server.Reply(await server.Next(), """{"turn":{"id":"turn_1"}}""");
        await send.WaitAsync(Within);
    }

    // #8051, P2: reading a number as the method's text threw, which ended the read and closed the transport under the open turn.
    [Fact]
    public async Task A_request_or_notification_whose_method_is_not_text_is_passed_over_and_the_session_goes_on()
    {
        await InATurn();

        server.Say("""{"id":9,"method":17}""");
        server.Say("""{"method":{"name":"x"},"params":{}}""");
        Ask("7", "[" + Size + "]");

        Assert.Single(await OpenWhen(1));
    }

    // #8051, P3: the contract opens a request only when every question in it can be shown whole.
    [Theory]
    [InlineData("\"Small\"")]
    [InlineData("{\"label\":\"Small\"}")]
    [InlineData("3")]
    public async Task A_question_whose_options_are_there_and_are_not_a_list_opens_nothing(string options)
    {
        await InATurn();

        Ask("7", """[{"id":"size","question":"Which size?","options":OPTIONS}]""".Replace("OPTIONS", options));
        Ask("8", "[" + Size + "]");

        var open = Assert.Single(await OpenWhen(1));
        Assert.Equal("item_8", adapter.Question(open)!.ItemId);
    }

    // #8055, P2: a secret-only request is answered by the adapter itself, at once. Read while turn/start was unanswered, it was answered
    // whatever turn it named. It now waits for the turn id, and only the confirmed turn's request is settled.
    [Theory]
    [InlineData("turn_1", true)]
    [InlineData("turn_other", false)]
    public async Task A_secret_only_request_read_before_the_turn_is_confirmed_is_settled_only_if_it_names_that_turn(string named, bool settled)
    {
        await Negotiated();
        var send = adapter.SendAsync(Env(Verb.Append, "plan it"), default);
        var start = await server.Next();

        Ask("7", "[" + Key + "]", named);

        Assert.True(await server.Silent());
        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send.WaitAsync(Within);
        if (!settled) { Assert.True(await server.Silent()); return; }
        var response = await server.Next();
        Assert.Equal(7, response.GetProperty("id").GetInt32());
        Assert.Equal("""{"answers":{"key":{"answers":[]}}}""", response.GetProperty("result").GetRawText());
        Assert.True(await server.Silent());
        Assert.Empty(await Open());
    }

    // #8055, P2: an answer waiting behind another write was written, and credited with the resolution, after the server had already
    // settled its request (the turn interrupted, or answered elsewhere).
    [Fact]
    public async Task An_answer_still_waiting_to_be_written_when_the_server_settles_its_request_is_not_written_and_not_credited()
    {
        await InATurn();
        Ask("7", "[" + Size + "]");
        Ask("8", "[" + Size + "]");
        var open = await OpenWhen(2);
        var (first, second) = (open.Single(q => adapter.Question(q)!.ItemId == "item_7"), open.Single(q => adapter.Question(q)!.ItemId == "item_8"));
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = adapter.AnswerAsync(first, Env(Verb.Answer, """{"size":"Large"}""", first), default);   // holds the line
        var late = Env(Verb.Answer, """{"size":"Small"}""", second);
        var waiting = adapter.AnswerAsync(second, late, default);                                           // waits behind it

        server.Say("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":8}}""");
        Ask("9", "[" + Size + "]");
        await OpenWhen(1);   // read in order: the resolution was handled while the second answer still waits
        server.Hold.SetResult();

        Assert.Equal(Outcome.Answered, (await held.WaitAsync(Within)).Outcome);
        var result = await waiting.WaitAsync(Within);
        Assert.Equal((Outcome.Stale, "stale:question-settled", true, S.RejectedStale), (result.Outcome, result.Reason, result.ProvenNoEffect, result.State));
        Assert.Equal(7, (await server.Next()).GetProperty("id").GetInt32());
        Assert.True(await server.Silent());   // nothing was written to request 8
        var events = await adapter.SubscribeAsync(0, default).TakeWhile(e => !(e.Kind == "question-closed" && e.QuestionId == second)).ToListAsync().AsTask().WaitAsync(Within);
        Assert.DoesNotContain(events, e => e.OperationId == late.Fields.OperationId && e.Kind is "question-answered" or "question-resolved");
        Assert.NotEqual(S.AnswerResolved, (await adapter.QueryOutcomeAsync(late.Fields.OperationId, default)).State);
    }

    // #8133 review: turn/completed read while an answer waited behind another write closed the turn, yet the answer was still written.
    [Fact]
    public async Task An_answer_still_waiting_to_be_written_when_its_turn_ends_is_not_written()
    {
        await InATurn();
        Ask("7", "[" + Size + "]");
        Ask("8", "[" + Size + "]");
        var open = await OpenWhen(2);
        var (first, second) = (open.Single(q => adapter.Question(q)!.ItemId == "item_7"), open.Single(q => adapter.Question(q)!.ItemId == "item_8"));
        server.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var held = adapter.AnswerAsync(first, Env(Verb.Answer, """{"size":"Large"}""", first), default);
        var waiting = adapter.AnswerAsync(second, Env(Verb.Answer, """{"size":"Small"}""", second), default);

        server.Say("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}""");
        await adapter.SubscribeAsync(0, default).FirstAsync(e => e.Kind == "turn-end:interrupted").AsTask().WaitAsync(Within);
        server.Hold.SetResult();

        Assert.Equal(Outcome.Answered, (await held.WaitAsync(Within)).Outcome);
        Assert.Equal((Outcome.Stale, "stale:question-settled"), (await waiting.WaitAsync(Within)) is var r ? (r.Outcome, r.Reason) : default);
        Assert.Equal(7, (await server.Next()).GetProperty("id").GetInt32());
        Assert.True(await server.Silent());
    }

    // #8133 review: a deferred secret-only request was answered after the server had settled it, or after its turn had already ended.
    [Theory]
    [InlineData("""{"method":"serverRequest/resolved","params":{"threadId":"thr_1","requestId":7}}""")]
    [InlineData("""{"method":"turn/completed","params":{"threadId":"thr_1","turn":{"id":"turn_1","status":"interrupted"}}}""")]
    public async Task A_deferred_secret_only_request_settled_before_the_turn_is_confirmed_is_never_answered(string settles)
    {
        await Negotiated();
        var send = adapter.SendAsync(Env(Verb.Append, "plan it"), default);
        var start = await server.Next();

        Ask("7", "[" + Key + "]");
        server.Say(settles);
        server.Reply(start, """{"turn":{"id":"turn_1"}}""");
        await send.WaitAsync(Within);

        Assert.True(await server.Silent());   // no response written to request 7
    }
}
