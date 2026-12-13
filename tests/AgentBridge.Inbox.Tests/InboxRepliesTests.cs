using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using Xunit;

// r-c/r-l staging: replies and agent mail to an inbox-owned session become inbox appends over its InboxHost, never typed.
public sealed class InboxRepliesTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "inbox-replies-tests", Guid.NewGuid().ToString("N"));
    readonly Runtime runtime = new();
    DateTimeOffset now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    InboxHost? host;

    public void Dispose() { host?.Dispose(); if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    async Task<InboxReplies> Replies()
    {
        host = new(OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key),
            "acct", runtime, () => now);
        await host.StartAsync();
        return new("acct", id => id == "ls" ? host : null, () => now);
    }

    static ReplyRequest Request(string text = "hello é 🚀", string? key = null) => new() { Id = "ls", Request = key ?? Guid.NewGuid().ToString(), Text = text };

    [Fact]
    public async Task A_persons_reply_is_one_next_turn_append_of_its_exact_text_and_a_retry_is_the_same_operation()
    {
        var replies = await Replies();
        var request = Request();

        Assert.Equal(new ReplyResult(AnswerOutcome.Delivered), await replies.ReplyAsync(request, "phone", default));
        now = now.AddSeconds(5); // a retry is a later call: its envelope differs, so it must find the operation, not admit again
        Assert.Equal(new ReplyResult(AnswerOutcome.Delivered), await replies.ReplyAsync(request, "phone", default));

        var sent = Assert.Single(runtime.Sent);
        Assert.Equal(request.Text, Encoding.UTF8.GetString(sent.Fields.Payload.Span));
        Assert.Equal((Guid.Parse(request.Request), Verb.Append, Schedule.NextTurn), (sent.Fields.OperationId, sent.Fields.Verb, sent.Fields.Schedule));
        Assert.Equal(new Destination("ls", AddressMode.SuccessorAllowed, null), sent.Fields.Destination);
        Assert.Equal(new Origin(OriginKind.Person, "phone", null), sent.Origin);
    }

    [Fact]
    public async Task An_agents_mail_carries_the_sending_session_as_its_origin()
    {
        var replies = await Replies();
        var mail = Request("from b") with { Sender = new DeliverySender("agent-b") };

        Assert.Equal(AnswerOutcome.Delivered, (await replies.ReplyAsync(mail, null, default)).Outcome);
        Assert.Equal(new Origin(OriginKind.Agent, "local", "agent-b"), Assert.Single(runtime.Sent).Origin);
    }

    [Fact]
    public async Task A_retry_drives_on_a_reply_still_in_custody()
    {
        var replies = await Replies();
        var request = Request();
        runtime.Next = new(Outcome.Refused, Reason: "backpressure:adapter-capacity", ProvenNoEffect: true);
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(request, null, default)).Outcome);

        runtime.Next = new(Outcome.Admitted, "turn-1", State: ReceiptState.ProviderAdmitted);
        now = now.AddSeconds(5);
        Assert.Equal(AnswerOutcome.Delivered, (await replies.ReplyAsync(request, null, default)).Outcome);
        Assert.Equal(2, runtime.Sent.Count(e => e.Fields.OperationId == Guid.Parse(request.Request)));
    }

    [Theory]
    [InlineData("text")]
    [InlineData("peer")]
    [InlineData("sender")]
    public async Task A_reused_key_that_is_not_a_retry_is_refused_without_driving_or_disclosing_the_first(string changed)
    {
        var replies = await Replies();
        var first = Request();
        runtime.Next = new(Outcome.Refused, Reason: "backpressure:adapter-capacity", ProvenNoEffect: true);
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(first, "phone", default)).Outcome);
        runtime.Next = new(Outcome.Admitted, "turn-1", State: ReceiptState.ProviderAdmitted);
        now = now.AddSeconds(5);

        var (other, peer) = changed switch
        {
            "text" => (first with { Text = "something else" }, "phone"),
            "peer" => (first, "laptop"),
            _ => (first with { Sender = new DeliverySender("agent-b") }, "phone"),
        };
        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "identity-conflict"), await replies.ReplyAsync(other, peer, default));
        Assert.Single(runtime.Sent);
    }

    [Fact]
    public async Task A_host_that_is_not_running_takes_no_custody_and_says_busy_not_queued()
    {
        host = new(OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key),
            "acct", runtime, () => now);
        var replies = new InboxReplies("acct", _ => host, () => now);

        var result = await replies.ReplyAsync(Request(), null, default);

        Assert.Equal((AnswerOutcome.Busy, InboxHost.Updating), (result.Outcome, result.Reason));
        Assert.Empty(runtime.Sent);
        // inputOwner is inbox but no host runs for it yet: retryable, never refused for good, never typed.
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:no-runtime"),
            await new InboxReplies("acct", _ => null, () => now).ReplyAsync(Request(), null, default));
    }

    [Fact]
    public async Task An_uncertain_runtime_call_is_unconfirmed_never_delivered()
    {
        var replies = await Replies();
        runtime.Next = new(Outcome.Unknown, Reason: "outcome-unknown:IOException");

        Assert.Equal(AnswerOutcome.Unconfirmed, (await replies.ReplyAsync(Request(), null, default)).Outcome);
    }

    [Theory]
    [InlineData("clear", "unsupported:clear")]
    [InlineData("attachment", "unsupported:attachments")]
    [InlineData("empty", "unsupported:empty")]
    [InlineData("key", "request must be a UUID")]
    public async Task What_the_inbox_cannot_carry_is_refused_before_custody(string kind, string reason)
    {
        var replies = await Replies();
        var request = kind switch
        {
            "clear" => Request() with { Clear = new SignedCommand { Body = "b", By = "d", Mac = "m" } },
            "attachment" => Request() with { Attachments = [new AttachmentRef { Id = "a" }] },
            "empty" => Request(""),
            _ => Request(key: "not-a-uuid"),
        };

        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, reason), await replies.ReplyAsync(request, null, default));
        Assert.Empty(runtime.Sent);
    }

    sealed class Runtime : IInboxAdapter
    {
        public readonly List<Envelope> Sent = [];
        public AdapterResult Next = new(Outcome.Admitted, "turn-1", State: ReceiptState.ProviderAdmitted);
        public Task<Negotiation> NegotiateAsync(CancellationToken ct) => Task.FromResult(new Negotiation(new(Enum.GetValues<Cap>()
            .Where(c => c != Cap.DurableIngestionQuery).ToDictionary(c => c, _ => Capability.Supported), 256 * 1024), Guid.NewGuid(), new(null, new HashSet<Guid>())));
        public Task<AdapterResult> SendAsync(Envelope e, CancellationToken ct) { Sent.Add(e); return Task.FromResult(Next); }
        public Task<AdapterResult> QueryOutcomeAsync(Guid id, CancellationToken ct) => Task.FromResult(new AdapterResult(Outcome.Unknown));
        public Task<AdapterResult> SteerAsync(Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> CancelAsync(Guid id, Guid epoch, string turn, long revision, CancelScope scope, CancellationToken ct) => throw new NotSupportedException();
        public Task<AdapterResult> AnswerAsync(Guid questionId, Envelope e, CancellationToken ct) => throw new NotSupportedException();
        public IAsyncEnumerable<RuntimeEvent> SubscribeAsync(long afterCursor, CancellationToken ct) => throw new NotSupportedException();
        public Task QuiesceAsync(CancellationToken ct) => Task.CompletedTask;
        public Task ResumeAsync(Guid runtimeEpoch, CancellationToken ct) => Task.CompletedTask;
    }
}
