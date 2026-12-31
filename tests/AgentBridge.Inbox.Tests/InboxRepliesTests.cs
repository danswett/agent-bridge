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
        store.SetOwner("ls", InputOwner.Legacy, InputOwner.Inbox); // a reply is admitted only to an inbox-owned session (#8306)
        return new("acct", () => store, woken.Add, () => now);
    }

    static ReplyRequest Request(string text = "hello é 🚀", string? key = null) => new() { Id = "ls", Request = key ?? Guid.NewGuid().ToString(), Text = text };

    [Fact]
    public async Task A_persons_reply_is_one_next_turn_append_of_its_exact_text_its_keeper_is_woken_and_a_retry_is_the_same_operation()
    {
        var replies = Replies();
        var request = Request();

        Assert.Equal(new ReplyResult(AnswerOutcome.Queued, "inbox:queued"), await replies.ReplyAsync(request, "phone", default));
        now = now.AddSeconds(5); // a retry is a later call: its envelope differs, so it must find the operation, not admit again
        Assert.Equal(new ReplyResult(AnswerOutcome.Queued, "inbox:queued"), await replies.ReplyAsync(request, "phone", default));

        var id = Guid.Parse(request.Request);
        Assert.Equal([id], store!.Outbox(0).Select(o => o.Op).Distinct());
        var sent = store.Load(id)!;
        Assert.Equal(request.Text, Encoding.UTF8.GetString(sent.Fields.Payload.Span));
        // Owner mail is urgent whatever its class (steering contract §4b), so a steering adapter takes it into a running turn.
        Assert.Equal((Verb.Append, Schedule.NextTurn, MessageClass.Urgent), (sent.Fields.Verb, sent.Fields.Schedule, sent.Fields.Class));
        Assert.Equal(new Destination("ls", AddressMode.SuccessorAllowed, null), sent.Fields.Destination);
        Assert.Equal(new Origin(OriginKind.Person, "phone", null), sent.Origin);
        Assert.Equal(["ls", "ls"], woken);
    }

    // headless ask_user Q3: a person's form answer is a targeted Answer to the keeper's epoch, fenced on the reported turn and question at
    // owner revision 0; its body names the fields given, an Other choice as its words. A text answer has no fields to send.
    [Fact]
    public void A_form_answer_is_one_targeted_answer_of_its_fields_and_a_retry_is_the_same_operation()
    {
        var replies = Replies();
        var (question, epoch) = (Guid.NewGuid(), Guid.NewGuid());
        using var fields = System.Text.Json.JsonDocument.Parse("""{"drink":"tea","extras":["milk",{"other":"honey"}],"why":{"other":"cold"},"n":2}""");
        var request = new AnswerRequest
        {
            Id = "ls", Question = "toolu_9", Request = Guid.NewGuid().ToString(),
            Fields = fields.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };

        Assert.Equal(new AnswerResult(AnswerOutcome.Queued, "inbox:queued"), replies.Answer(request, "phone", question, epoch, "acp-turn-3"));
        now = now.AddSeconds(5);
        Assert.Equal(new AnswerResult(AnswerOutcome.Queued, "inbox:queued"), replies.Answer(request, "phone", question, epoch, "acp-turn-3"));

        var id = Guid.Parse(request.Request);
        Assert.Equal([id], store!.Outbox(0).Select(o => o.Op).Distinct());
        var sent = store.Load(id)!;
        Assert.Equal("""{"drink":"tea","extras":["milk","honey"],"why":"cold","n":2}""", Encoding.UTF8.GetString(sent.Fields.Payload.Span));
        Assert.Equal((Verb.Answer, Schedule.NextEligibleBoundary, "application/json"), (sent.Fields.Verb, sent.Fields.Schedule, sent.Fields.ContentType));
        Assert.Equal(new Destination("ls", AddressMode.Exact, epoch), sent.Fields.Destination);
        Assert.Equal(("acp-turn-3", 0L, (Guid?)question), (sent.Fields.ExpectedTurnId, sent.Fields.ExpectedOwnerRevision, sent.Fields.QuestionId));
        Assert.Equal(new Origin(OriginKind.Person, "phone", null), sent.Origin);
        Assert.Equal(["ls", "ls"], woken);

        var text = request with { Request = Guid.NewGuid().ToString(), Fields = null, Text = "tea" };
        Assert.Equal(new AnswerResult(AnswerOutcome.Refused, "answer:not-the-forms-fields"), replies.Answer(text, "phone", question, epoch, "acp-turn-3"));
        Assert.Equal(AnswerOutcome.Refused, replies.Answer(request with { Request = "not-a-uuid" }, "phone", question, epoch, "acp-turn-3").Outcome);
    }

    // §4: the host is its answers' sender and its custody is this store, so a settled answer is acknowledged before the next is admitted: a
    // session's later questions are answered past its two protected answer slots. A retry of an admitted answer reads its retained outcome
    // whatever became of its form; the same request saying anything else, or from another sender, is refused.
    [Fact]
    public void Settled_answers_free_their_slots_for_the_next_question_and_a_retry_reads_its_retained_outcome()
    {
        var replies = Replies();
        var epoch = Guid.NewGuid();
        using var fields = System.Text.Json.JsonDocument.Parse("""{"drink":"tea"}""");
        AnswerRequest Asked() => new()
        {
            Id = "ls", Question = "toolu_9", Request = Guid.NewGuid().ToString(),
            Fields = fields.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()),
        };
        var (first, firstQuestion) = (Asked(), Guid.Empty);
        for (var i = 0; i < 4; i++)
        {
            var request = i == 0 ? first : Asked();
            var question = Guid.NewGuid();
            if (i == 0) { firstQuestion = question; }
            Assert.Null(replies.Answered(request, "phone", question));
            Assert.Equal(AnswerOutcome.Queued, replies.Answer(request, "phone", question, epoch, $"acp-turn-{i}").Outcome);
            var id = Guid.Parse(request.Request);
            Assert.Null(store!.Transition(id, store.Outcome(id)!.Value.Revision, new(ReceiptState.AnswerResolved)));
        }

        Assert.Equal(new AnswerResult(AnswerOutcome.Delivered), replies.Answered(first, "phone", firstQuestion));
        Assert.Equal(AnswerOutcome.Refused, replies.Answered(first, "laptop", firstQuestion)!.Outcome);
        using var other = System.Text.Json.JsonDocument.Parse("""{"drink":"coffee"}""");
        var changed = first with { Fields = other.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone()) };
        Assert.Equal(new AnswerResult(AnswerOutcome.Refused, "identity-conflict"), replies.Answered(changed, "phone", firstQuestion));
    }

    // §4: replies to a long-lived session are acknowledged once settled, so the session takes far more than its 128 live/unacknowledged
    // records over its life; unsettled ones still count, and a full session is backpressured, never evicted.
    [Fact]
    public async Task Settled_replies_free_their_slots_so_a_long_lived_session_keeps_taking_replies()
    {
        var replies = Replies();
        for (var i = 0; i < 400; i++)
        {
            var request = Request($"reply {i}");
            Assert.Equal(new ReplyResult(AnswerOutcome.Queued, "inbox:queued"), await replies.ReplyAsync(request, "phone", default));
            var id = Guid.Parse(request.Request);
            Assert.Null(store!.Transition(id, store.Outcome(id)!.Value.Revision, new(ReceiptState.Processed)));
        }
        var unsettled = 0;
        ReplyResult last;
        while ((last = await replies.ReplyAsync(Request($"waiting {unsettled}"), "phone", default)).Outcome == AnswerOutcome.Queued) { unsettled++; }
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "backpressure: session"), last);
        Assert.InRange(unsettled, 1, 120);
    }

    // #10727 review: only backpressure is a busy known to have taken nothing (its sender is told nothingSent and retries under a new id). A
    // replay of a reply delivered and collected a day ago is refused sequence-closed: it may have been taken, so it is unconfirmed, never busy.
    [Fact]
    public async Task A_replay_of_a_collected_reply_is_unconfirmed_not_busy()
    {
        var replies = Replies();
        var request = Request();
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(request, "phone", default)).Outcome);
        var id = Guid.Parse(request.Request);
        Assert.Null(store!.Transition(id, store.Outcome(id)!.Value.Revision, new(ReceiptState.Processed)));
        store.AckSettled("ls", Verb.Append);
        now += InboxStore.Retention;
        Assert.Equal(1, store.Collect());
        Assert.Equal(new ReplyResult(AnswerOutcome.Unconfirmed, "sequence-closed"), await replies.ReplyAsync(request, "phone", default));
    }

    // Attachments the host staged go as an InboxPrompt body naming them, words optional; the files must be the request's, one for one.
    [Fact]
    public async Task A_reply_with_staged_files_appends_them_with_its_words_and_needs_no_words()
    {
        var replies = Replies();
        var file = new InboxPromptFile(Path.Combine(root, "abc-shot.png"), "shot.png", "image/png", 11);
        var request = Request("") with { Attachments = [new() { Id = Guid.NewGuid().ToString() }] };

        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "unsupported:attachments"), await replies.ReplyAsync(request, "phone", default, [file, file]));
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(request, "phone", default, [file])).Outcome);

        var sent = store!.Load(Guid.Parse(request.Request))!;
        Assert.Equal(InboxPrompt.ContentType, sent.Fields.ContentType);
        var body = InboxPrompt.Decode(sent.Fields.Payload.Span)!;
        Assert.Equal("", body.Text);
        Assert.Equal([file], body.Files);
    }
    [Fact]
    public async Task An_agents_mail_carries_the_sending_session_as_its_origin()
    {
        var replies = Replies();
        var mail = Request("from b") with { Sender = new DeliverySender("agent-b") };

        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(mail, null, default)).Outcome);
        Assert.Equal(new Origin(OriginKind.Agent, "local", "agent-b"), store!.Load(Guid.Parse(mail.Request))!.Origin);
        // An agent's mail is normal unless the host granted its urgent as the typed lane would (steering contract §2).
        Assert.Equal(MessageClass.Normal, store.Load(Guid.Parse(mail.Request))!.Fields.Class);
        var urgent = Request("now") with { Sender = new DeliverySender("agent-b"), Urgent = true };
        await replies.ReplyAsync(urgent, null, default);
        Assert.Equal(MessageClass.Urgent, store.Load(Guid.Parse(urgent.Request))!.Fields.Class);
        // A retry the host decided again (a grant lapsed, a restart) is still a retry: the first receipt, the first class.
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(urgent with { Urgent = false }, null, default)).Outcome);
        Assert.Equal(MessageClass.Urgent, store.Load(Guid.Parse(urgent.Request))!.Fields.Class);
    }

    // The keeper delivers it; a retry then reports what the keeper's drain recorded. Only runtime ingestion is delivered (inbox-contract §1):
    // a write the provider admitted can still be lost with its transport, so it stays queued, and an uncertain handoff is never delivered.
    [Theory]
    [InlineData("admitted", AnswerOutcome.Queued, "inbox:provider-admitted")]
    [InlineData("ingested", AnswerOutcome.Delivered, null)]
    [InlineData("uncertain", AnswerOutcome.Unconfirmed, InboxHost.Dispatching)]
    // #10374: a turn or runtime that ended without proof the mail was processed is final and its body gone: never queued (the sender would
    // wait for good) nor delivered, but stale with the honest reason, so the sender knows to send again.
    [InlineData("admitted:turn-settled", AnswerOutcome.Stale, Receipt.TurnSettled)]
    [InlineData("admitted:runtime-gone", AnswerOutcome.Stale, Receipt.RuntimeGone)]
    [InlineData("ingested:turn-settled", AnswerOutcome.Stale, Receipt.TurnSettled)]
    [InlineData("ingested:runtime-gone", AnswerOutcome.Stale, Receipt.RuntimeGone)]
    // #10374 (Eng R8): a steer is delivered once its turn ran on to its own end; one whose turn did not is stale, so it is sent again.
    [InlineData("admitted:steer-settled", AnswerOutcome.Delivered, null)]
    [InlineData("admitted:steer-unconfirmed", AnswerOutcome.Stale, Receipt.SteerUnconfirmed)]
    public async Task A_retry_reports_the_receipt_the_keeper_recorded(string recorded, AnswerOutcome outcome, string? reason)
    {
        var replies = Replies();
        var request = Request();
        Assert.Equal(AnswerOutcome.Queued, (await replies.ReplyAsync(request, null, default)).Outcome);
        var id = Guid.Parse(request.Request);
        var (receipt, revision, _) = store!.Outcome(id)!.Value;
        Assert.Null(store.Transition(id, revision, recorded.Split(':') switch
        {
            ["admitted"] => receipt.Move(ReceiptState.ProviderAdmitted, "turn-1"),
            ["ingested"] => receipt.Move(ReceiptState.RuntimeIngested, "turn-1"),
            ["admitted", var ended] => receipt.Move(ReceiptState.ProviderAdmitted, ended),
            ["ingested", var ended] => receipt.Move(ReceiptState.RuntimeIngested, ended),
            _ => receipt.Uncertain(InboxHost.Dispatching),
        }));
        now = now.AddSeconds(5);
        Assert.Equal(new ReplyResult(outcome, reason), await replies.ReplyAsync(request, null, default));
        Assert.Single(store.Outbox(0).Select(o => o.Op).Distinct());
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

    // FABLE-TURNS-REVIEW step 7: a host-admitted cancel is one metadata-only CancelTurn fenced on the reported turn and runtime epoch, as its
    // sender; the keeper is woken; a retry of its key is the same operation and another turn under that key is refused.
    [Fact]
    public void A_turn_cancel_is_one_fenced_cancel_record_and_a_retry_is_the_same_operation()
    {
        var replies = Replies();
        var (key, epoch, lead) = (Guid.NewGuid(), Guid.NewGuid(), new Origin(OriginKind.Agent, "local", "chief"));

        Assert.Equal(new ReplyResult(AnswerOutcome.Queued, "inbox:cancel-requested"), replies.Cancel("ls", key, "acp-turn-1", epoch, lead));
        now = now.AddSeconds(5);
        Assert.Equal(new ReplyResult(AnswerOutcome.Queued, "inbox:cancel-requested"), replies.Cancel("ls", key, "acp-turn-1", epoch, lead));
        // A same-key call that fenced a later turn (a lookup race) replays the first for its caller; another caller's is still a conflict.
        Assert.Equal(new ReplyResult(AnswerOutcome.Queued, "inbox:cancel-requested"), replies.Cancel("ls", key, "acp-turn-2", epoch, lead));
        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "identity-conflict"),
            replies.Cancel("ls", key, "acp-turn-2", epoch, new Origin(OriginKind.Agent, "local", "other")));

        var sent = store!.Load(key)!;
        Assert.Equal((Verb.CancelTurn, "acp-turn-1", 0L, 0), (sent.Fields.Verb, sent.Fields.ExpectedTurnId, sent.Fields.ExpectedOwnerRevision, sent.Fields.Payload.Length));
        Assert.Equal(new Destination("ls", AddressMode.Exact, epoch), sent.Fields.Destination);
        Assert.Equal(lead, sent.Origin);
        Assert.Equal(["ls", "ls"], woken);
    }
}