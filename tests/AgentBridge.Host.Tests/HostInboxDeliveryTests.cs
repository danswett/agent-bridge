using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

// L5 activation cut 2 and the inbox side of L3c-2: a reply, lane mail and a launch's first prompt to an inbox-owned session are one append
// each to the signed-in account's store, and the session's keeper is woken; nothing is typed.
public sealed class HostInboxDeliveryTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "host-inbox-delivery-tests", Guid.NewGuid().ToString("N"));
    // Under temp, as every other staging test's: PrivateFolder narrows it to this user, which failed in a hosted runner's checkout (main, Dec 15).
    readonly string staging = Path.Combine(Path.GetTempPath(), "abhid-" + Guid.NewGuid().ToString("N"));
    readonly List<string> woken = [];
    readonly List<string> logged = [];
    DateTimeOffset now = new(2026, 12, 14, 3, 0, 0, TimeSpan.Zero);
    string? account = "acct";
    string? readOnly;

    public void Dispose()
    {
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
        if (Directory.Exists(staging)) { Directory.Delete(staging, true); }
    }

    HostInboxDelivery Open(HostInbox inbox, params string[] owned)
    {
        foreach (var session in owned) { Assert.Null(inbox.OrCreate()!.SetOwner(session, InputOwner.Legacy, InputOwner.Inbox)); }
        return new(inbox, () => account, () => readOnly, (session, _) => { woken.Add(session); return Task.FromResult(true); }, () => now, logged.Add)
        { BusyRetry = TimeSpan.Zero };
    }

    static ReplyRequest Reply(string session = "s1") => new() { Id = session, Request = Guid.NewGuid().ToString(), Text = "next" };

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_launchs_first_prompt_is_appended_once_under_its_request_for_the_session_its_keeper_named()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var launch = Guid.NewGuid();
        delivery.Hold(launch, "start here é", "phone");
        delivery.Hold(launch, "a replay's prompt", "laptop");

        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);
        Assert.Null(await delivery.DeliverFirstPromptAsync(launch, "s1", default)); // a keeper.session retry: already in the store

        var sent = inbox.OrCreate()!.Load(launch)!;
        Assert.Equal("start here é", Encoding.UTF8.GetString(sent.Fields.Payload.Span));
        Assert.Equal(("s1", "phone"), (sent.Fields.Destination.LogicalSessionId, sent.Origin.Host));
        Assert.Equal(["s1"], woken);
        Assert.Empty(logged);
    }

    // #7218 verdict follow-up: an agent's headless launch keeps its authenticated agent origin on the first prompt (never a person's), as an
    // agent's later mail does; a person's launch stays a person's.
    [Theory]
    [InlineData("agent:launcher-session", AgentBridge.Inbox.Contract.OriginKind.Agent, "launcher-session")]
    [InlineData("phone", AgentBridge.Inbox.Contract.OriginKind.Person, null)]
    public async Task A_first_prompt_keeps_the_launching_agents_origin(string peer, AgentBridge.Inbox.Contract.OriginKind kind, string? sender)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the inbox store is DPAPI-sealed
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        var launch = Guid.NewGuid();
        delivery.Hold(launch, "go", peer);
        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);
        var origin = inbox.OrCreate()!.Load(launch)!.Origin;
        Assert.Equal((kind, sender), (origin.Kind, origin.Session));
    }

    // headless ask_user Q3: a form answer is admitted only for a form the session's keeper reported, addressed to its epoch and turn under the
    // bridge question id the host derives from the ask_user call; one not reported (yet, or forgotten in a host restart) is busy, never typed.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_form_answer_is_admitted_only_for_a_form_its_keeper_reported_and_goes_to_that_keepers_epoch_and_turn()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        var epoch = Guid.NewGuid();
        var question = AgentBridge.Inbox.Adapters.Copilot.CopilotAcpAdapter.FormQuestionId("s1", "toolu_9");
        var request = new AnswerRequest
        {
            Id = "s1", Question = "toolu_9", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["drink"] = System.Text.Json.JsonSerializer.SerializeToElement("tea") },
        };

        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, "inbox:question-not-open"), await delivery.AnswerAsync(request, "phone", default));
        var questions = new KeeperQuestions();
        delivery.OpenQuestion = questions.Find;
        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, "inbox:question-not-open"), await delivery.AnswerAsync(request, "phone", default));
        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, "inbox:not-owned"), await delivery.AnswerAsync(request with { Id = "s2" }, "phone", default));
        questions.Open("s1", question, epoch, "acp-turn-2");

        Assert.Equal(AnswerOutcome.Queued, (await delivery.AnswerAsync(request, "phone", default)).Outcome);
        var sent = inbox.OrCreate()!.Load(Guid.Parse(request.Request))!;
        Assert.Equal((Verb.Answer, (Guid?)question, "acp-turn-2"), (sent.Fields.Verb, sent.Fields.QuestionId, sent.Fields.ExpectedTurnId));
        Assert.Equal(new Destination("s1", AddressMode.Exact, epoch), sent.Fields.Destination);
        Assert.Equal(["s1"], woken);
        readOnly = "read-only";
        Assert.Equal(AnswerOutcome.Refused, (await delivery.AnswerAsync(request, "phone", default)).Outcome);
    }

    // R5 (P6b3): a Claude keeper's question is shown under its bridge id, so an answer names that id; a permission's approve or deny is said
    // to the keeper as Allow or Deny, a form's fields as given, and a retry after the question went is told what came of it, not refused.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_claude_keepers_question_is_answered_under_its_id_a_permission_said_as_allow_or_deny()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1", "s2");
        var questions = new KeeperQuestions();
        delivery.OpenQuestion = questions.Find;
        var (epoch, permission, form) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        AskedQuestion Approval() => new("toolu_1", AskedKind.Approval, "Bash", [new(AskedQuestion.Decision, null, null, AskedType.Choice,
            [new(AskedQuestion.Allow, null), new(AskedQuestion.Deny, null)], false)], "ls");
        AnswerRequest Answer(Guid question, string field, string value, string session = "s1") => new()
        {
            Id = session, Question = question.ToString("D"), Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { [field] = System.Text.Json.JsonSerializer.SerializeToElement(value) },
        };
        string Sent(AnswerRequest r) => Encoding.UTF8.GetString(inbox.OrCreate()!.Load(Guid.Parse(r.Request))!.Fields.Payload.Span);

        var approve = Answer(permission, "decision", "approve");
        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, "inbox:question-not-open"), await delivery.AnswerAsync(approve, "phone", default));
        questions.Open("s1", permission, epoch, "turn-1", Approval());
        Assert.Equal(AnswerOutcome.Queued, (await delivery.AnswerAsync(approve, "phone", default)).Outcome);
        Assert.Equal("""{"decision":"Allow"}""", Sent(approve));
        var sent = inbox.OrCreate()!.Load(Guid.Parse(approve.Request))!;
        Assert.Equal(((Guid?)permission, "turn-1", epoch), (sent.Fields.QuestionId, sent.Fields.ExpectedTurnId, sent.Fields.Destination.RuntimeEpoch));

        questions.Close("s1", permission, epoch, "turn-1");
        Assert.Equal(AnswerOutcome.Queued, (await delivery.AnswerAsync(approve, "phone", default)).Outcome);
        Assert.Equal(AnswerOutcome.Queued, delivery.Answered(approve, "phone")?.Outcome);
        Assert.Equal(new AnswerResult(AnswerOutcome.Refused, "identity-conflict"), await delivery.AnswerAsync(approve, "laptop", default));

        var again = Guid.NewGuid();
        questions.Open("s1", again, epoch, "turn-2", Approval());
        var deny = Answer(again, "decision", "deny");
        Assert.Equal(AnswerOutcome.Queued, (await delivery.AnswerAsync(deny, "phone", default)).Outcome);
        Assert.Equal("""{"decision":"Deny"}""", Sent(deny));

        // A session's two answer slots are both taken (nothing settles them here): another session's form.
        questions.Open("s2", form, epoch, "turn-3", new("toolu_3", AskedKind.Form, "Which?", [new("Pick", null, null, AskedType.Choice, [new("approve", null)], true)]));
        var picked = Answer(form, "Pick", "approve", "s2");
        Assert.Equal(AnswerOutcome.Queued, (await delivery.AnswerAsync(picked, "phone", default)).Outcome);
        Assert.Equal("""{"Pick":"approve"}""", Sent(picked));
    }

    // The prompt belongs to the account it launched under: signed out or signed in as another, it waits (busy) and goes nowhere else.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_first_prompt_waits_for_its_own_account_and_a_launch_with_none_held_appends_nothing()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var launch = Guid.NewGuid();
        delivery.Hold(launch, "hello", "phone");

        account = null;
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:unavailable"), await delivery.DeliverFirstPromptAsync(launch, "s1", default));
        account = "other";
        Assert.Equal(AnswerOutcome.Busy, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);
        Assert.Empty(inbox.OrCreate()!.Outbox(0));
        account = "acct";
        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);

        Assert.Null(await delivery.DeliverFirstPromptAsync(Guid.NewGuid(), "s1", default));
        Assert.Single(inbox.OrCreate()!.Outbox(0));
        Assert.Equal(["s1"], woken);
        Assert.Contains(logged, line => line.Contains("no first prompt is held", StringComparison.Ordinal));
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_prompt_never_committed_is_let_go_and_no_more_than_the_store_keeps_are_held()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var refused = Guid.NewGuid();
        delivery.Hold(refused, "never started", "phone");
        now += HostInboxDelivery.HeldFor + TimeSpan.FromSeconds(1);
        var launches = Enumerable.Range(0, HostInboxDelivery.MaxHeld + 1).Select(_ => Guid.NewGuid()).ToList();
        // #7803: the launcher is told which launch was not held, so it refuses that one instead of starting it without its prompt.
        Assert.Equal(launches.Select((_, i) => i < HostInboxDelivery.MaxHeld), launches.Select(launch => delivery.Hold(launch, "go", "phone")).ToList());
        Assert.True(delivery.Hold(launches[0], "a replay's prompt", "phone"));
        account = null;
        Assert.False(delivery.Hold(Guid.NewGuid(), "go", "phone"));
        account = "acct";

        Assert.Null(await delivery.DeliverFirstPromptAsync(refused, "s1", default));
        Assert.Null(await delivery.DeliverFirstPromptAsync(launches[^1], "s1", default));
        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launches[0], "s1", default))!.Outcome);
        Assert.Contains(logged, line => line.Contains("was not held", StringComparison.Ordinal));
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_is_appended_and_wakes_the_keeper_and_signed_out_read_only_or_not_inbox_owned_it_takes_no_custody()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");

        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(Reply(), "phone", default)).Outcome);
        Assert.Equal(["s1"], woken);

        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:not-owned"), await delivery.ReplyAsync(Reply("legacy"), "phone", default));
        readOnly = "read-only for now";
        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "read-only for now"), await delivery.ReplyAsync(Reply(), "phone", default));
        readOnly = null;
        account = null;
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:unavailable"), await delivery.ReplyAsync(Reply(), "phone", default));
        account = "acct";
        Assert.Single(inbox.OrCreate()!.Outbox(0));
        Assert.Equal(["s1"], woken);
    }

    // The launch answers Started before its first prompt is appended; a reply arriving in between, or while the host is read-only, never
    // overtakes it: the keeper drains in admission order.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_that_comes_before_the_first_prompt_is_appended_after_it()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox);
        var (launch, nonce, session) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        var store = inbox.OrCreate()!;
        Assert.Null(store.BeginLaunch(launch, nonce));
        Assert.Null(store.Register(launch, nonce, "keeper-1"));
        Assert.Null(store.NameSession(launch, "keeper-1", session));
        delivery.Hold(launch, "instructions", "phone");

        readOnly = "read-only for now";
        Assert.Equal(AnswerOutcome.Busy, (await delivery.DeliverFirstPromptAsync(launch, session, default))!.Outcome);
        readOnly = null;
        var reply = Reply(session);
        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(reply, "phone", default)).Outcome);

        Assert.Equal([launch, Guid.Parse(reply.Request)], store.Outbox(0).Select(o => o.Op).Distinct());
        Assert.Null(await delivery.DeliverFirstPromptAsync(launch, session, default));
    }

    // A headless session's reply carries attachments as a console reply does (the same uploads, peer and limits): staged privately and named
    // in the append, consumed once the store takes it, released when it does not, and a retry finds the same files, so the same operation.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_replys_attachments_are_staged_and_named_in_its_append_and_a_retry_is_the_same_operation()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var files = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        var delivery = Open(inbox, "s1");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var id = Upload(files, png, "phone", "Screen Shot.png");
        var reply = Reply() with { Text = "what is this?", Attachments = [new() { Id = id }] };

        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "this host does not take attachments; send the reply without them"),
            await delivery.ReplyAsync(reply, "phone", default));
        delivery.Attachments = files;
        // Another device's upload is not this one's to send.
        Assert.Equal(AnswerOutcome.Refused, (await delivery.ReplyAsync(reply, "laptop", default)).Outcome);
        // A key already used by other words conflicts: nothing is taken, the staged copy goes, the attachment stays for another try.
        var used = Reply() with { Text = "earlier" };
        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(used, "phone", default)).Outcome);
        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "identity-conflict"), await delivery.ReplyAsync(reply with { Request = used.Request }, "phone", default));
        Assert.Equal(1, files.Count);
        Assert.Empty(Directory.GetFiles(staging));

        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(reply, "phone", default)).Outcome);
        Assert.Equal(0, files.Count);
        var sent = inbox.OrCreate()!.Load(Guid.Parse(reply.Request))!;
        Assert.Equal(InboxPrompt.ContentType, sent.Fields.ContentType);
        var body = InboxPrompt.Decode(sent.Fields.Payload.Span)!;
        Assert.Equal("what is this?", body.Text);
        var file = Assert.Single(body.Files);
        Assert.Equal(("Screen-Shot.png", "image/png", png.Length), (file.Name, file.MimeType, file.Size));
        Assert.Equal(png, File.ReadAllBytes(file.Path));

        // A retry (the reply's result was lost) reuses the staged files; the attachment itself went with the first.
        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(reply, "phone", default)).Outcome);
        Assert.Equal(2, inbox.OrCreate()!.Outbox(0).Select(o => o.Op).Distinct().Count());
    }

    // Agent attachments (S1): files an agent's send put in the store, under the peer LiteDeliver names that agent by, reach its mail as an
    // owner's uploads reach a reply.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task An_agents_files_put_for_its_send_are_staged_in_the_mail_to_a_headless_session()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var files = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        var delivery = Open(inbox, "s1");
        delivery.Attachments = files;
        var source = Path.Combine(root, "report.txt");
        File.WriteAllText(source, "the numbers");
        var peer = AgentBridge.Host.Lite.LiteAttachments.Peer("machine-a", "agent_bridge_0123456789abcdef");
        var key = new byte[32];
        var request = Guid.NewGuid().ToString("D");
        var put = await AgentBridge.Host.Lite.LiteAttachments.PutAsync(files, peer, [source], default, request, key);
        var mail = Reply() with { Request = request, Text = "see the report", Attachments = [.. put.Select(f => new AttachmentRef { Id = f.Id })] };

        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(mail, peer, default)).Outcome);

        var body = InboxPrompt.Decode(inbox.OrCreate()!.Load(Guid.Parse(mail.Request))!.Fields.Payload.Span)!;
        var file = Assert.Single(body.Files);
        Assert.Equal(("report.txt", "the numbers"), (file.Name, File.ReadAllText(file.Path)));
        Assert.Equal(0, files.Count);

        // A retry of the same send (its answer was lost) puts the same files under the same ids, and is the same mail, not a conflict.
        var again = await AgentBridge.Host.Lite.LiteAttachments.PutAsync(files, peer, [source], default, request, key);
        Assert.Equal(put, again);
        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(mail, peer, default)).Outcome);
        Assert.Single(inbox.OrCreate()!.Outbox(0).Select(o => o.Op).Distinct());
    }

    static string Upload(AttachmentStore files, byte[] bytes, string peer, string name)
    {
        var start = new AttachmentStart
        {
            Attachment = Guid.NewGuid().ToString(), Name = name, Type = "image/png", Size = bytes.Length,
            Sha256 = Attachments.Base64Url(SHA256.HashData(bytes)),
        };
        Assert.False(files.Start(peer, start).Complete);
        Assert.True(files.Chunk(peer, new() { Attachment = start.Attachment, Offset = 0, Data = Convert.ToBase64String(bytes) }).Complete);
        return start.Attachment;
    }

    // A first prompt its keeper committed, still busy after the ack's few tries, is retried in the background: it is never purged as an
    // uncommitted hold, it is appended once the store takes it without another ack or reply, and it is dropped only after RetryFor.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_committed_first_prompt_still_busy_is_retried_in_the_background_until_the_store_takes_it()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        Assert.Null(inbox.OrCreate()!.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox));
        using var delivery = new HostInboxDelivery(inbox, () => account, () => readOnly, (session, _) => { lock (woken) { woken.Add(session); } return Task.FromResult(true); },
            () => now, line => { lock (logged) { logged.Add(line); } })
        { BusyRetry = TimeSpan.Zero, RetryAfter = TimeSpan.FromMilliseconds(1), MaxRetryAfter = TimeSpan.FromMilliseconds(5) };
        var (launch, late) = (Guid.NewGuid(), Guid.NewGuid());
        delivery.Hold(launch, "start here", "phone");

        readOnly = "read-only for now";
        Assert.Equal(AnswerOutcome.Busy, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);
        var retry = delivery.RetryOf(launch)!;
        now += HostInboxDelivery.HeldFor + TimeSpan.FromSeconds(1);
        delivery.Hold(late, "later", "phone"); // purges holds never committed; the committed one stays
        readOnly = null;
        await retry.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal([launch], inbox.OrCreate()!.Outbox(0).Select(o => o.Op).Distinct());
        Assert.Equal(["s1"], woken);

        readOnly = "read-only for now";
        Assert.Equal(AnswerOutcome.Busy, (await delivery.DeliverFirstPromptAsync(late, "s1", default))!.Outcome);
        retry = delivery.RetryOf(late)!;
        now += HostInboxDelivery.RetryFor + TimeSpan.FromSeconds(1);
        await retry.WaitAsync(TimeSpan.FromSeconds(10)); // the background retries stop; launch instructions never expire
        lock (logged) { Assert.Contains(logged, line => line.Contains("stays held", StringComparison.Ordinal)); }
        readOnly = null;
        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(late, "s1", default))!.Outcome);
        Assert.Equal([launch, late], inbox.OrCreate()!.Outbox(0).Select(o => o.Op).Distinct());
    }
}