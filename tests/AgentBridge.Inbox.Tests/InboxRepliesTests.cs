using System.Text;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using Xunit;

// r-c/r-l staging: replies and agent mail to an inbox-owned session become inbox appends, never typed. Admission is host-side and
// append-only, and the session's keeper is woken to deliver it (Eng L5 ruling: InboxHost runs in the keeper).
public sealed class InboxRepliesTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "inbox-replies-tests", Guid.NewGuid().ToString("N"));
    readonly List<string> woken = [];
    DateTimeOffset now = new(2026, 12, 13, 12, 0, 0, TimeSpan.Zero);
    InboxStore? store;

    public void Dispose() { store?.Dispose(); if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    InboxReplies Replies()
    {
        store = OperatingSystem.IsWindows() ? InboxStore.Open(root, "acct", () => now) : InboxStore.Open(root, "acct", () => now, (key, _) => key);
        return new("acct", () => store, woken.Add, () => now);
    }

    static ReplyRequest Request(string text = "hello é 🚀", string? key = null) => new() { Id = "ls", Request = key ?? Guid.NewGuid().ToString(), Text = text };

    [Fact]
    public async Task A_persons_reply_is_one_next_turn_append_of_its_exact_text_its_keeper_is_woken_and_a_retry_is_the_same_operation()
    {
        var replies = Replies();
        var request = Request();

        Assert.Equal(new ReplyResult(AnswerOutcome.Queued), await replies.ReplyAsync(request, "phone", default));
        now = now.AddSeconds(5); // a retry is a later call: its envelope differs, so it must find the operation, not admit again
        Assert.Equal(new ReplyResult(AnswerOutcome.Queued), await replies.ReplyAsync(request, "phone", default));

        var id = Guid.Parse(request.Request);
        Assert.Equal([id], store!.Outbox(0).Select(o => o.Op).Distinct());
        var sent = store.Load(id)!;
        Assert.Equal(request.Text, Encoding.UTF8.GetString(sent.Fields.Payload.Span));
        Assert.Equal((Verb.Append, Schedule.NextTurn), (sent.Fields.Verb, sent.Fields.Schedule));
        Assert.Equal(new Destination("ls", AddressMode.SuccessorAllowed, null), sent.Fields.Destination);
        Assert.Equal(new Origin(OriginKind.Person, "phone", null), sent.Origin);
        Assert.Equal(["ls", "ls"], woken);
    }

    [Fact]
    public async Task An_agents_mail_carries_the_sending_session_as_its_origin()
    {
        var replies = Replies();
        var mail = Request("from b") with { Sender = new DeliverySender("agent-b") };

        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(mail, null, default)).Outcome);
        Assert.Equal(new Origin(OriginKind.Agent, "local", "agent-b"), store!.Load(Guid.Parse(mail.Request))!.Origin);
    }

    // The keeper delivers it; a retry then reports what the keeper's drain recorded. Provider admission alone is not delivery (only the
    // runtime ingesting it is), and an uncertain handoff, before or after admission, is never delivered.
    [Theory]
    [InlineData("uncertain", AnswerOutcome.Unconfirmed)]
    [InlineData("admitted", AnswerOutcome.Queued)]
    [InlineData("admitted,uncertain", AnswerOutcome.Unconfirmed)]
    [InlineData("admitted,ingested", AnswerOutcome.Delivered)]
    [InlineData("ingested", AnswerOutcome.Delivered)]
    public async Task A_retry_reports_the_receipt_the_keeper_recorded(string steps, AnswerOutcome outcome)
    {
        var replies = Replies();
        var request = Request();
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(request, null, default)).Outcome);
        var id = Guid.Parse(request.Request);
        foreach (var step in steps.Split(','))
        {
            var (receipt, revision, _) = store!.Outcome(id)!.Value;
            Assert.Null(store.Transition(id, revision, step switch
            {
                "uncertain" => receipt.Uncertain(InboxHost.Dispatching),
                "admitted" => receipt.Move(ReceiptState.ProviderAdmitted, "turn-1"),
                _ => receipt.Move(ReceiptState.RuntimeIngested),
            }));
        }
        now = now.AddSeconds(5);
        Assert.Equal(outcome, (await replies.ReplyAsync(request, null, default)).Outcome);
        Assert.Single(store!.Outbox(0).Select(o => o.Op).Distinct());
    }

    [Theory]
    [InlineData("text")]
    [InlineData("peer")]
    [InlineData("sender")]
    public async Task A_reused_key_that_is_not_a_retry_is_refused_without_disclosing_the_first(string changed)
    {
        var replies = Replies();
        var first = Request();
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(first, "phone", default)).Outcome);
        now = now.AddSeconds(5);

        var (other, peer) = changed switch
        {
            "text" => (first with { Text = "something else" }, "phone"),
            "peer" => (first, "laptop"),
            _ => (first with { Sender = new DeliverySender("agent-b") }, "phone"),
        };
        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "identity-conflict"), await replies.ReplyAsync(other, peer, default));
        Assert.Equal(first.Text, Encoding.UTF8.GetString(store!.Load(Guid.Parse(first.Request))!.Fields.Payload.Span));
        Assert.Single(woken);
    }

    // inputOwner is inbox but its store cannot be opened here: retryable, never refused for good, never typed.
    [Fact]
    public async Task An_unavailable_store_takes_no_custody_and_says_busy()
    {
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:unavailable"),
            await new InboxReplies("acct", () => null, woken.Add, () => now).ReplyAsync(Request(), null, default));
        Assert.Empty(woken);
    }

    [Theory]
    [InlineData("clear", "unsupported:clear")]
    [InlineData("attachment", "unsupported:attachments")]
    [InlineData("empty", "unsupported:empty")]
    [InlineData("key", "request must be a UUID")]
    public async Task What_the_inbox_cannot_carry_is_refused_before_custody(string kind, string reason)
    {
        var replies = Replies();
        var request = kind switch
        {
            "clear" => Request() with { Clear = new SignedCommand { Body = "b", By = "d", Mac = "m" } },
            "attachment" => Request() with { Attachments = [new AttachmentRef { Id = "a" }] },
            "empty" => Request(""),
            _ => Request(key: "not-a-uuid"),
        };

        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, reason), await replies.ReplyAsync(request, null, default));
        Assert.Empty(store!.Outbox(0));
        Assert.Empty(woken);
    }
}
