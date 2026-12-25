using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host;
using AgentBridge.Inbox.Contract;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

// The keeper tells the host what an open question asks: only a host whose keeper.session ack said it takes that, only content that is
// whole and within the caps, read once and replayed as read. Every other host and adapter is sent exactly the five members it always was.
[Collection(KeeperQuestionAlone.Name)]
public sealed class KeeperQuestionContentTests
{
    internal static AskedQuestion Form(string message = "Pick", string native = "item_1", int fields = 1, int options = 2) => new(native, AskedKind.Form, message,
        [.. Enumerable.Range(0, fields).Select(f => new AskedField($"f{f}", null, null, AskedType.Choice, [.. Enumerable.Range(0, options).Select(o => new AskedOption($"o{o}"))]))]);
    static AskedQuestion Approval(string input) => new("call_1", AskedKind.Approval, "Run a command",
        [new(AskedQuestion.Decision, null, null, AskedType.Choice, [new(AskedQuestion.Allow), new(AskedQuestion.Deny)])], input);

    [Fact]
    public async Task A_form_an_approval_and_a_question_without_content_are_each_sent_as_exactly_the_agreed_text()
    {
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host);
        var form = keeper.Open(new("item_1", AskedKind.Form, "Pick a size", [
            new("size", "Size", "How big", AskedType.Choice, [new("Small", "Fits one"), new("Large")], AllowOther: true),
            new("tags", null, null, AskedType.Multi, [new("a")]), new("why", null, null, AskedType.Text, [])]));
        var approval = keeper.Open(Approval("""{"command":"git status"}"""));
        var bare = keeper.Open();
        await keeper.Settled();
        Assert.Equal(QuestionKeeper.Five(form)[..^1] + ""","asked":{"nativeId":"item_1","kind":"form","message":"Pick a size","fields":[{"name":"size","title":"Size","description":"How big","type":"choice","options":[{"value":"Small","description":"Fits one"},{"value":"Large"}],"allowOther":true},{"name":"tags","type":"multi","options":[{"value":"a"}],"allowOther":false},{"name":"why","type":"text","options":[],"allowOther":false}]}}""",
            Assert.Single(host.About(form)));
        Assert.Equal(QuestionKeeper.Five(approval)[..^1] + ""","asked":{"nativeId":"call_1","kind":"approval","message":"Run a command","fields":[{"name":"decision","type":"choice","options":[{"value":"Allow"},{"value":"Deny"}],"allowOther":false}],"input":"{\"command\":\"git status\"}"}}""",
            Assert.Single(host.About(approval)));
        Assert.Equal($$"""{"request":"11111111-1111-1111-1111-111111111111","session":"sess_1","question":"{{bare:D}}","epoch":"33333333-3333-3333-3333-333333333333","turn":"turn-1"}""", Assert.Single(host.About(bare)));
    }

    [Theory]
    [InlineData("message", 8192, null), InlineData("message", 8193, "asked:message-over-8KiB")]
    // Two bytes a character: 4,097 of them are under the cap counted as characters and over it as the bytes sent.
    [InlineData("wide", 4096, null), InlineData("wide", 4097, "asked:message-over-8KiB")]
    [InlineData("input", 16384, null), InlineData("input", 16385, "asked:input-over-16KiB")]
    [InlineData("native", 256, null), InlineData("native", 257, "asked:native-id-not-256-printable"), InlineData("control", 0, "asked:native-id-not-256-printable")]
    [InlineData("fields", 8, null), InlineData("fields", 9, "asked:over-8-fields")]
    [InlineData("options", 16, null), InlineData("options", 17, "asked:over-16-options")]
    // Not content the keeper may send in part: nothing asked, not showable whole (Invalid), an adapter that throws, and text within every
    // cap that escaping makes larger than one message.
    [InlineData("none", 0, "asked:none"), InlineData("invalid", 0, "asked:no-fields")]
    [InlineData("throws", 0, "asked:InvalidOperationException"), InlineData("escapes", 8192, "asked:over-one-message")]
    public async Task A_question_at_a_cap_is_sent_whole_and_one_over_it_or_not_whole_is_sent_without_content_never_cut_and_logged_without_it(string what, int size, string? why)
    {
        var asked = what switch
        {
            "message" => Form(new string('m', size)), "wide" => Form(new string('é', size)), "escapes" => Form(new string('\u0001', size)),
            "input" => Approval(new string('i', size)), "native" => Form(native: new string('n', size)), "control" => Form(native: "item\u0007"),
            "fields" => Form(fields: size), "options" => Form(options: size), "invalid" => Form(fields: 0), _ => null,
        };
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host);
        keeper.Adapter.Throws = what == "throws";
        var question = keeper.Open(asked);
        await keeper.Settled();
        var sent = Assert.Single(host.About(question));
        // Without content the whole log is one line: the question and the reason, nothing of the message or the input.
        Assert.Equal(why is null ? [] : [$"keeper: question {question:D} is reported without what it asks ({why})"], keeper.Log);
        if (why is not null) { Assert.Equal(QuestionKeeper.Five(question), sent); return; }
        using var read = JsonDocument.Parse(sent);
        var said = read.RootElement.GetProperty("asked");
        Assert.Equal((asked!.NativeId, asked.Message, asked.Input, asked.Fields.Count, asked.Fields[0].Options.Count),
            (said.GetProperty("nativeId").GetString(), said.GetProperty("message").GetString(), said.TryGetProperty("input", out var input) ? input.GetString() : null,
                said.GetProperty("fields").GetArrayLength(), said.GetProperty("fields")[0].GetProperty("options").GetArrayLength()));
    }

    [Fact]
    public async Task What_a_question_asks_is_read_once_and_replayed_unchanged_to_a_later_host_after_the_adapter_stops_returning_it()
    {
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host);
        var question = keeper.Open(Form("Pick a size"));
        keeper.Say("question", question); // said twice: reported again, not read again
        await keeper.Settled();
        keeper.Adapter.Asks.Clear();
        var later = new QuestionHost();
        await keeper.Name(later);
        Assert.Equal(1, keeper.Adapter.Reads[question]);
        Assert.Contains("\"message\":\"Pick a size\"", later.About(question)[0]);
        Assert.Equal([.. host.About(question), .. later.About(question)], Enumerable.Repeat(host.About(question)[0], 3));
    }

    [Theory]
    [InlineData("""{"result":"committed","questionContent":true}""", true)]
    [InlineData("""{"result":"committed"}""", false), InlineData("""{"result":"committed","questionContent":false}""", false)]
    [InlineData("""{"result":"committed","questionContent":"true"}""", false), InlineData("""{"result":"committed","questionContent":1}""", false)]
    [InlineData("""{"result":"committed","questionContent":null}""", false), InlineData("""["questionContent",true]""", false)]
    public async Task Content_is_sent_only_to_a_host_whose_session_ack_said_exactly_true_and_any_other_host_is_sent_the_five_members(string ack, bool takes)
    {
        var host = new QuestionHost();
        using var keeper = await QuestionKeeper.On(host, ack);
        var question = keeper.Open(Form());
        await keeper.Settled();
        var sent = Assert.Single(host.About(question));
        if (takes) { Assert.Contains("\"asked\":{", sent); } else { Assert.Equal(QuestionKeeper.Five(question), sent); }
        Assert.Empty(keeper.Log);
    }

    [Fact]
    public async Task What_a_host_takes_is_what_the_latest_naming_said_so_a_rollback_is_sent_five_members_and_a_later_host_the_kept_content()
    {
        var (first, rolledBack, updated) = (new QuestionHost(), new QuestionHost(), new QuestionHost());
        using var keeper = await QuestionKeeper.On(first);
        var before = keeper.Open(Form("One"));
        await keeper.Settled();
        await keeper.Name(rolledBack, """{"result":"committed"}""");
        var during = keeper.Open(Form("Two"));
        await keeper.Settled();
        Assert.Equal((QuestionKeeper.Five(before), QuestionKeeper.Five(during)), (Assert.Single(rolledBack.About(before)), Assert.Single(rolledBack.About(during))));
        await keeper.Name(updated);
        Assert.Equal((first.About(before)[0], true), (Assert.Single(updated.About(before)), Assert.Single(updated.About(during)).Contains("\"message\":\"Two\"")));
        // A connection not named yet (a reconnect in progress) has said nothing: a form opened then is sent the five members.
        keeper.Current = new QuestionHost();
        var unnamed = keeper.Open(Form("Three"));
        await keeper.Settled();
        Assert.Equal(QuestionKeeper.Five(unnamed), Assert.Single(keeper.Current.About(unnamed)));
    }

    [Fact]
    public async Task An_adapter_that_cannot_say_what_it_asks_is_reported_exactly_as_before_whatever_the_host_takes()
    {
        foreach (var ack in new[] { """{"result":"committed"}""", QuestionKeeper.Takes })
        {
            var host = new QuestionHost();
            using var keeper = await QuestionKeeper.On(host, ack, new PlainAdapter());
            var question = keeper.Open(Form()); // the fake's content is there to be read, and nothing reads it
            await keeper.Settled();
            Assert.Equal(QuestionKeeper.Five(question), Assert.Single(host.About(question)));
            Assert.Equal((0, 0), (keeper.Adapter.Reads.Count, keeper.Log.Length));
        }
    }

    [Fact]
    public async Task An_open_that_fails_is_tried_again_with_its_content_and_one_the_host_refuses_is_logged_once_and_never_sent_again_without_it()
    {
        var host = new QuestionHost { Fails = true };
        using var keeper = await QuestionKeeper.On(host);
        var retried = keeper.Open(Form());
        await QuestionKeeper.Until(() => keeper.Log.Length > 1);
        host.Fails = false;
        await QuestionKeeper.Until(() => host.About(retried).Length > 0);
        Assert.Equal((true, 1), (Assert.Single(host.About(retried)).Contains("\"asked\":{"), keeper.Adapter.Reads[retried]));

        var refuses = new QuestionHost(text => text.Contains("\"asked\"") ? new { result = "refused", reason = "bad-argument", message = "no" } : null);
        await keeper.Name(refuses);
        Assert.Single(refuses.About(retried));
        var refused = keeper.Open(Form());
        await keeper.Settled();
        await Task.Delay(50); // several of the 10 ms tries a retry would have made
        Assert.Contains("\"asked\":{", Assert.Single(refuses.About(refused)));
        // Once each: the form replayed to this host by the naming, and the one opened on it.
        Assert.Equal(Enumerable.Repeat("keeper: the host refused a form's report (bad-argument)", 2), keeper.Log.Where(line => line.Contains("refused")));
    }
}

// These run after the parallel classes, not beside them. KeeperQuestionReportsTests replays (ReportAllAsync) as soon as a later report is in,
// without waiting for the resolve it wrote before it to be handled, and passes only while that call is slow the first time it runs in the
// process (it is compiled then). A class beside it that names a session first makes it fast: unchanged, that test then failed 6 runs of 25.
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class KeeperQuestionAlone { public const string Name = "Keeper question reports, after the parallel classes"; }

// An adapter that only reports (the Copilot adapter on this base), and one that can also say what its questions ask.
class PlainAdapter : IInboxAdapter
{
    public Task<Negotiation> NegotiateAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<AdapterResult> SendAsync(Envelope envelope, CancellationToken ct) => throw new NotSupportedException();
    public Task<AdapterResult> SteerAsync(Envelope envelope, CancellationToken ct) => throw new NotSupportedException();
    public Task<AdapterResult> CancelAsync(Guid controlId, Guid runtimeEpoch, string expectedTurnId, long expectedOwnerRevision, CancelScope scope, CancellationToken ct) => throw new NotSupportedException();
    public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope envelope, CancellationToken ct) => throw new NotSupportedException();
    public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
    public Task<AdapterResult> QueryOutcomeAsync(Guid operationId, CancellationToken ct) => throw new NotSupportedException();
    public Task QuiesceAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => throw new NotSupportedException();
}

sealed class QuestionAdapter : PlainAdapter, IQuestionSource
{
    public readonly ConcurrentDictionary<Guid, AskedQuestion> Asks = [];
    public readonly ConcurrentDictionary<Guid, int> Reads = [];
    public volatile bool Throws;
    public AskedQuestion? Asked(Guid questionId)
    {
        Reads.AddOrUpdate(questionId, 1, (_, n) => n + 1);
        return Throws ? throw new InvalidOperationException("the runtime went") : Asks.GetValueOrDefault(questionId);
    }
}

// A host's end of the keeper's connection: each request's data as the channel sends it (ProtocolJson), and the host's answer.
sealed class QuestionHost(Func<string, object?>? answer = null) : IClientChannel
{
    readonly List<string> sent = [];
    public volatile bool Fails;
    // A request waits here after the host has it, for a test to do something while it is on its way.
    public volatile TaskCompletionSource? Hold;
    public string PeerId => "host";
    public string PeerName => PeerId;
    public string PeerKind => PeerId;
    public bool IsOpen => true;
    public Task Closed => Task.Delay(Timeout.Infinite);
    public ChannelReader<ChannelEvent> Events => Channel.CreateUnbounded<ChannelEvent>().Reader;
    public Exception? CloseReason => null;
    public string[] About(Guid question) { lock (sent) { return [.. sent.Where(s => s.Contains(question.ToString("D"), StringComparison.Ordinal))]; } }
    public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    public async Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
    {
        if (Fails) { throw new IOException("the host went"); }
        Assert.Equal(KeeperQuestionOp.Op, op);
        var text = JsonSerializer.Serialize(data, ProtocolJson.Options);
        lock (sent) { sent.Add(text); }
        if (Hold is { } held) { await held.Task.WaitAsync(TimeSpan.FromSeconds(10), ct); }
        return JsonSerializer.SerializeToElement(new { ok = true, result = answer?.Invoke(text) ?? new { result = "recorded" } });
    }
    public Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
        throw new NotSupportedException();
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// A keeper's question reports over fakes: one session, one turn, fixed ids, so a request's whole text can be asserted.
sealed class QuestionKeeper : IDisposable
{
    public const string Takes = """{"result":"committed","questionContent":true}""";
    public static string Five(Guid question) =>
        $$"""{"request":"11111111-1111-1111-1111-111111111111","session":"sess_1","question":"{{question:D}}","epoch":"33333333-3333-3333-3333-333333333333","turn":"turn-1"}""";
    public readonly QuestionAdapter Adapter = new();
    public volatile QuestionHost Current;
    readonly KeeperQuestionReports reports;
    readonly Channel<RuntimeEvent> events = Channel.CreateUnbounded<RuntimeEvent>();
    readonly CancellationTokenSource stop = new();
    readonly List<string> log = [], marks = [];
    long cursor, handled;
    QuestionKeeper(QuestionHost host, IInboxAdapter? adapter)
    {
        Current = host;
        reports = new(Guid.Parse("11111111-1111-1111-1111-111111111111"), () => "sess_1", Guid.Parse("33333333-3333-3333-3333-333333333333"), () => Current,
            line => { lock (log) { log.Add(line); } }, adapter: adapter ?? Adapter) { Retry = TimeSpan.FromMilliseconds(10) };
        _ = reports.RunAsync(Counted(), stop.Token);
    }

    // Counts each event once RunAsync has handled it (asked for the next), so a test can act only after an event has taken effect.
    async IAsyncEnumerable<RuntimeEvent> Counted([EnumeratorCancellation] CancellationToken ct = default)
    {
        await foreach (var e in events.Reader.ReadAllAsync(ct))
        {
            yield return e;
            Interlocked.Increment(ref handled);
        }
    }
    // Everything said so far has been handled, without sending anything to a host (Settled needs a host that answers).
    public Task Consumed()
    {
        var said = Interlocked.Read(ref cursor);
        return Until(() => Interlocked.Read(ref handled) >= said);
    }

    // A keeper whose session was named on that host, which answered the naming with that ack.
    public static async Task<QuestionKeeper> On(QuestionHost host, string ack = Takes, IInboxAdapter? adapter = null)
    {
        var keeper = new QuestionKeeper(host, adapter);
        await keeper.Name(host, ack);
        return keeper;
    }
    // Without the lines about Settled's own marker forms.
    public string[] Log { get { lock (log) { return [.. log.Where(line => !marks.Any(line.Contains))]; } } }
    public async Task Name(QuestionHost host, string ack = Takes)
    {
        Current = host;
        using var said = JsonDocument.Parse(ack);
        await reports.ReportAllAsync(host, default, KeeperQuestionReports.TakesContent(said.RootElement)).WaitAsync(TimeSpan.FromSeconds(10));
    }
    public Guid Open(AskedQuestion? asked = null)
    {
        var question = Guid.NewGuid();
        if (asked is not null) { Adapter.Asks[question] = asked; }
        Say("question", question);
        return question;
    }
    public void Say(string kind, Guid question) =>
        events.Writer.TryWrite(new(Interlocked.Increment(ref cursor), kind, null, kind == "question" ? "turn-1" : null, question, null));

    // Everything said so far has been handled: events are handled in order and a request reaches the fake before its handler moves on,
    // so once a form opened now is with the host, whatever an earlier event was going to send has been sent.
    public async Task Settled()
    {
        var mark = Guid.NewGuid();
        lock (log) { marks.Add(mark.ToString("D")); }
        Say("question", mark);
        await Until(() => Current.About(mark).Length > 0);
    }
    public static async Task Until(Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!done()) { Assert.True(DateTime.UtcNow < deadline, "timed out"); await Task.Delay(5); }
    }
    public void Dispose() => stop.Cancel();
}
