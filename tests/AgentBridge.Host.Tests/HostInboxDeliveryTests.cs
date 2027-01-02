using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Host;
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

    // Copilot on #8507: a host that accepted a supervisor's hand-over (#8403) takes no new inbox work. A reply or an answer is busy, so its
    // sender retries it to the next host, and nothing is appended or woken; the keepers go on with the turns they already hold.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_host_handing_over_takes_no_new_reply_or_answer()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        delivery.Leaving = () => true;
        var answer = new AnswerRequest { Id = "s1", Question = "toolu_9", Request = Guid.NewGuid().ToString(), Fields = new Dictionary<string, System.Text.Json.JsonElement>() };

        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, HostInboxDelivery.HandingOver), await delivery.ReplyAsync(Reply(), "phone", default));
        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, HostInboxDelivery.HandingOver), await delivery.AnswerAsync(answer, "phone", default));
        Assert.Empty(inbox.OrCreate()!.Outbox(0));
        Assert.Empty(woken);
    }

    // Copilot on #10794: a retry of a reply this host already took, once it is handing over, is told its retained outcome, never busy, which
    // its sender would take as nothing sent and send again. Nothing is appended or woken for it, and an owner's retry does not wake a held
    // session again (Copilot on #10794: PersonWrote is headless.Wake).
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_host_handing_over_tells_a_retried_reply_what_became_of_it()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var wrote = new List<string>();
        delivery.PersonWrote = wrote.Add;
        var reply = Reply() with { Sender = new DeliverySender("owner", Owner: true) };
        var first = await delivery.ReplyAsync(reply, "phone", default);
        Assert.Equal(AnswerOutcome.Queued, first.Outcome);
        woken.Clear();
        wrote.Clear();
        delivery.Leaving = () => true;

        Assert.Equal(first.Outcome, (await delivery.ReplyAsync(reply, "phone", default)).Outcome);
        Assert.Single(inbox.OrCreate()!.Outbox(0));
        Assert.Empty(woken);
        Assert.Empty(wrote);
    }

    // Chief S54: mail to a headless session whose turn is still running (an ACP session takes one prompt per turn) tells its sender it is
    // held behind that turn and for how long, not merely queued; with no open turn it reads as before.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_queued_behind_a_running_turn_says_how_long_that_turn_has_run()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        TimeSpan? age = null;
        delivery.TurnAge = session => session == "s1" ? age : throw new InvalidOperationException();
        Assert.Equal("inbox:queued", (await delivery.ReplyAsync(Reply(), "phone", default)).Reason);
        age = TimeSpan.FromMinutes(47.9);
        var held = await delivery.ReplyAsync(Reply(), "phone", default);
        Assert.Equal((AnswerOutcome.Queued, "inbox:queued; held behind a turn running 47 min"), (held.Outcome, held.Reason));
        delivery.TurnAge = _ => throw new InvalidOperationException();
        Assert.Equal("inbox:queued", (await delivery.ReplyAsync(Reply(), "phone", default)).Reason);
    }

    // #10374 (A, Eng R8): an owner's message the store took wakes a session an update holds; agent mail, mail with no sender (agent mail can
    // arrive so) and mail not taken do not.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task Only_an_owners_message_the_store_took_wakes_a_held_session()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        var wrote = new List<string>();
        delivery.PersonWrote = wrote.Add;
        await delivery.ReplyAsync(Reply() with { Sender = new DeliverySender("lead") }, "phone", default);
        await delivery.ReplyAsync(Reply(), "phone", default);
        await delivery.ReplyAsync(Reply("s2") with { Sender = new DeliverySender("owner", Owner: true) }, "phone", default);
        Assert.Empty(wrote);
        await delivery.ReplyAsync(Reply() with { Sender = new DeliverySender("owner", Owner: true) }, "phone", default);
        Assert.Equal(["s1"], wrote);
    }

    // #8075 review: only mail still queued is held behind the turn; a retried reply the runtime already admitted (an injected steer) is not.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_retried_reply_already_admitted_is_not_said_to_be_held_behind_the_turn()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        delivery.TurnAge = _ => TimeSpan.FromMinutes(5);
        var reply = Reply();
        Assert.Equal("inbox:queued; held behind a turn running 5 min", (await delivery.ReplyAsync(reply, "phone", default)).Reason);
        Assert.Null(inbox.OrCreate()!.Transition(Guid.Parse(reply.Request), 1, new Receipt(ReceiptState.Queued).Move(ReceiptState.ProviderAdmitted)));
        Assert.Equal((AnswerOutcome.Queued, "inbox:provider-admitted"), await delivery.ReplyAsync(reply, "phone", default) is var r ? (r.Outcome, r.Reason) : default);
    }

    // Copilot on #10796: a host handing over takes no new turn cancel (busy, nothing appended or woken); one it already took is told its outcome,
    // through the retry path and through Cancel itself under the same key (StuckTurnCancelService has no retry path of its own).
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_host_handing_over_takes_no_new_turn_cancel()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var (key, person) = (Guid.NewGuid(), new Origin(OriginKind.Person, "local", null));
        var queued = delivery.Cancel("s1", key, "acp-turn-1", Guid.NewGuid(), person);
        var taken = inbox.OrCreate()!.Outbox(0).Count;
        woken.Clear();
        delivery.Leaving = () => true;

        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, HostInboxDelivery.HandingOver), delivery.Cancel("s1", Guid.NewGuid(), "acp-turn-1", Guid.NewGuid(), person));
        Assert.Equal(queued, delivery.Cancel("s1", key, "acp-turn-1", Guid.NewGuid(), person));
        Assert.Equal(queued, delivery.CancelRetry(key, "s1", person));
        Assert.Equal(taken, inbox.OrCreate()!.Outbox(0).Count);
        Assert.Empty(woken);
    }
    // #8174 review: a retry of an admitted turn cancel reports its retained outcome even once the host is read-only (it admits nothing new);
    // a key that is not that caller's cancel of that session is no retry (null); a store that cannot be read is busy, not "no retry".
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_cancel_retry_reports_the_first_outcome_even_read_only_and_busy_when_the_store_is_unavailable()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        var (key, person) = (Guid.NewGuid(), new Origin(OriginKind.Person, "local", null));
        var queued = new ReplyResult(AnswerOutcome.Queued, ReplyResult.InboxQueued + "cancel-requested");
        Assert.Equal(queued, delivery.Cancel("s1", key, "acp-turn-1", Guid.NewGuid(), person));
        readOnly = "refused: read-only";
        Assert.Equal(queued, delivery.CancelRetry(key, "S1", person));
        Assert.Null(delivery.CancelRetry(key, "s2", person));
        Assert.Null(delivery.CancelRetry(key, "s1", new(OriginKind.Agent, "local", "lead")));
        Assert.Null(delivery.CancelRetry(Guid.NewGuid(), "s1", person));
        account = null;
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:unavailable"), delivery.CancelRetry(key, "s1", person));
    }

    // #8075 review: mail the dispatcher holds for good (revision-limit, no-effect retries spent) stays queued but never runs when the turn
    // ends, so it is not said to be held behind that turn.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_the_dispatcher_holds_for_good_is_not_said_to_be_held_behind_the_turn()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        delivery.TurnAge = _ => TimeSpan.FromMinutes(5);
        foreach (var hold in new[] { "revision-limit", "no-effect-retries-exhausted: no change" })
        {
            var reply = Reply();
            Assert.Equal("inbox:queued; held behind a turn running 5 min", (await delivery.ReplyAsync(reply, "phone", default)).Reason);
            Assert.Null(inbox.OrCreate()!.Transition(Guid.Parse(reply.Request), 1, new Receipt(ReceiptState.Queued) with { Reason = InboxHost.Held + hold }));
            Assert.Equal((AnswerOutcome.Queued, "inbox:held: " + hold), await delivery.ReplyAsync(reply, "phone", default) is var r ? (r.Outcome, r.Reason) : default);
        }
    }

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

    // #8568: a host at its store's metadata cap held every launch's first prompt and answered Started, and the keeper's append was refused
    // forever. Hold now refuses (the launcher answers NotHeld) when a new session's first append would not fit, naming the component.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_first_prompt_is_not_held_when_the_store_has_no_room_for_a_new_sessions_append()
    {
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = OneSession };
        using var delivery = Open(inbox);
        Assert.Null(Admit(inbox.OrCreate()!, "s0").Refused);
        var launch = Guid.NewGuid();
        Assert.False(delivery.Hold(launch, "start", "phone"));
        Assert.Contains(logged, l => l.Contains($"launch {launch:D}'s first prompt was not held: backpressure: metadata", StringComparison.Ordinal));
    }

    // #9988 review: a launch refused for room is told why (the store's component), not the generic NotHeld.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_first_prompt_refused_for_room_names_the_component_to_the_launcher()
    {
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = OneSession };
        using var delivery = Open(inbox);
        Assert.Null(Admit(inbox.OrCreate()!, "s0").Refused);
        Assert.Equal("backpressure: metadata", delivery.Hold(Guid.NewGuid(), "start", "phone", []));
    }

    // #8585 review: room for one new session must not let two held prompts through before either keeper appends; the second would answer
    // Started while its append is refused. Each hold counts the prompts already held for the account.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_second_first_prompt_is_not_held_on_the_room_an_unappended_held_prompt_already_needs()
    {
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = OneSession };
        using var delivery = Open(inbox);
        var (first, second) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.True(delivery.Hold(first, "start", "phone"));
        Assert.True(delivery.Hold(first, "a replay's prompt", "phone")); // a repeat is not refused
        Assert.False(delivery.Hold(second, "start", "phone"));
        Assert.Contains(logged, l => l.Contains($"launch {second:D}'s first prompt was not held: backpressure: metadata", StringComparison.Ordinal));
    }

    // #8568: the host sweeps its own store (it is the custodian of every append it admits, contract §4): settled rows are acknowledged and
    // collected after retention, with no keeper drain, and a store still at its cap after GC is host attention until it frees.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void The_host_sweep_acks_and_collects_settled_mail_without_a_keeper_and_raises_attention_while_still_at_the_cap()
    {
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = OneSession };
        var store = inbox.OrCreate()!;
        var e = Mail("s0");
        Assert.Null(store.Admit(e).Refused);
        Assert.Null(store.Transition(e.Fields.OperationId, 1, new Receipt(ReceiptState.Queued).Move(ReceiptState.Processed)));

        inbox.Sweep();
        Assert.True(store.Outcome(e.Fields.OperationId)!.Value.Acked);
        Assert.Contains("stuck at its cap", inbox.Attention, StringComparison.Ordinal);
        Assert.False(inbox.Owns("s0")); // an ownership read's clear does not hide the stuck alarm
        Assert.Contains("stuck at its cap", inbox.Attention, StringComparison.Ordinal);

        now += TimeSpan.FromHours(25); // past the 24-hour retention (contract §4)
        inbox.Sweep();
        Assert.Null(store.Outcome(e.Fields.OperationId));
        Assert.Null(inbox.Attention);
    }

    // #8585 review: a store left by another account still charges the host-wide caps, so the sweep acks and collects it too, by its folder.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void The_host_sweep_also_acks_and_collects_another_accounts_store()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        account = "other";
        var e = Mail("s0", "other");
        var store = inbox.OrCreate()!;
        Assert.Null(store.Admit(e).Refused);
        Assert.Null(store.Transition(e.Fields.OperationId, 1, new Receipt(ReceiptState.Queued).Move(ReceiptState.Processed)));
        account = "acct";

        inbox.Sweep();
        now += TimeSpan.FromHours(25);
        inbox.Sweep();
        account = "other";
        Assert.Null(inbox.OrCreate()!.Outcome(e.Fields.OperationId));
    }

    // #8585 review (GdKt2): after a switch to an account whose store cannot be created at the host-wide cap, the sweep still maintains every
    // other account's store (which is what frees the cap) and raises the stuck attention, instead of throwing before it reaches them.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void The_host_sweep_maintains_other_stores_when_the_signed_in_store_is_refused()
    {
        var e = Mail("s0", "other");
        long db;
        using (var first = new HostInbox(root, () => account, () => now))
        {
            account = "other";
            var store = first.OrCreate()!;
            Assert.Null(store.Admit(e).Refused);
            Assert.Null(store.Transition(e.Fields.OperationId, 1, new Receipt(ReceiptState.Queued).Move(ReceiptState.Processed)));
            db = store.Usage().Db;
        }
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = StoreLimits.Default with { Db = db } };
        account = "acct";
        Assert.Throws<StoreBackpressureException>(() => inbox.OrCreate());

        inbox.Sweep();
        Assert.NotNull(inbox.Attention);
        now += TimeSpan.FromHours(25);
        inbox.Sweep();
        account = "other";
        Assert.Null(inbox.OrCreate()!.Outcome(e.Fields.OperationId));
    }

    // Room for exactly one session's first append and the protected reserve it holds, as measured on a scratch store.
    StoreLimits OneSession
    {
        get
        {
            using var scratch = new HostInbox(Path.Combine(root, "scratch"), () => account, () => now);
            Assert.Null(Admit(scratch.OrCreate()!, "x").Refused);
            var u = scratch.OrCreate()!.Usage();
            return StoreLimits.Default with { Metadata = u.Metadata + u.ReservedMetadata };
        }
    }

    Envelope Mail(string session, string owner = "acct")
    {
        var bytes = Encoding.UTF8.GetBytes("hi");
        return Envelope.Create(new(1, Guid.NewGuid(), owner, new(session, AddressMode.Exact, Guid.NewGuid()), Guid.NewGuid(), 1, 1,
            Verb.Append, MessageClass.Normal, Schedule.NextEligibleBoundary, null, null, null, "text/plain", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)), bytes, now, null, "corr", null, null), new(OriginKind.Person, "pc", null));
    }

    (Receipt? Receipt, string? Refused) Admit(InboxStore store, string session) => store.Admit(Mail(session));
    // #8568 item 4: `inbox clear-ended` previews the ended sessions' rows, clears only on a typed yes and only the total previewed, and never
    // touches a live session.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task Clear_ended_previews_then_clears_only_ended_sessions_on_a_typed_yes_and_refuses_a_changed_total()
    {
        using var inbox = new HostInbox(root, () => account, () => now, logged.Add);
        var store = inbox.OrCreate()!;
        foreach (var s in new[] { "gone", "gone", "live" }) { Assert.Null(Admit(store, s).Refused); }
        Func<string, bool> live = s => s == "live";
        Task<System.Text.Json.JsonElement> Call(AgentBridge.Local.LocalEndpoint _, object data) =>
            Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(data), live)));
        async Task<(int, string)> Run(string typed)
        {
            var output = new StringWriter();
            return (await InboxCommands.ClearEndedAsync(["inbox", "clear-ended"], root, () => false, new StringReader(typed + "\n"), output, TextWriter.Null, Call), output.ToString());
        }

        var (code, said) = await Run("no");
        Assert.Equal(0, code);
        Assert.Contains("gone  2", said, StringComparison.Ordinal);
        Assert.DoesNotContain("  live  ", said, StringComparison.Ordinal);
        Assert.Contains("Nothing cleared.", said, StringComparison.Ordinal);
        Assert.Equal(3, store.HeldSessions().Sum(s => s.Ops));
        Assert.StartsWith("refused:", Assert.Throws<InvalidOperationException>(() =>
            inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(new { apply = true, expect = "0" }), live)).Message);
        Assert.Equal(4, await InboxCommands.ClearEndedAsync(["inbox", "clear-ended"], root, () => false, null, TextWriter.Null, TextWriter.Null, Call)); // piped: refused

        (code, said) = await Run("yes");
        Assert.Equal(0, code);
        Assert.Contains("Cleared 2 operation(s).", said, StringComparison.Ordinal);
        Assert.Equal(new (string, int)[] { ("live", 1) }, store.HeldSessions());
        Assert.Contains(logged, l => l.Contains("cleared 2 of 2 operations of 1 ended sessions", StringComparison.Ordinal));
    }

    // #8593 P2-1: the confirmation binds the previewed operations, not their count: a different ended set of the same size is refused.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task Clear_ended_refuses_a_different_set_of_the_same_size()
    {
        using var inbox = new HostInbox(root, () => account, () => now, logged.Add);
        var store = inbox.OrCreate()!;
        foreach (var s in new[] { "a", "a", "b", "b" }) { Assert.Null(Admit(store, s).Refused); }
        var ended = "a";
        Task<System.Text.Json.JsonElement> Call(AgentBridge.Local.LocalEndpoint _, object data)
        {
            object result;
            try { result = inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(data), s => s != ended); }
            catch (InvalidOperationException e) { throw new AgentBridge.Local.HostErrorException(e.Message); }
            ended = "b";
            return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(result));
        }
        var error = new StringWriter();
        Assert.Equal(4, await InboxCommands.ClearEndedAsync(["inbox", "clear-ended"], root, () => false, new StringReader("yes\n"), TextWriter.Null, error, Call));
        Assert.StartsWith("refused: the ended sessions' mail changed since the preview", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(4, store.HeldSessions().Sum(s => s.Ops));
    }

    // #8593 review (Hgf64): the digest binds the previewed set exactly: a session whose name holds the separators cannot pass for two others.
    [Fact]
    public void Clear_ended_digest_tells_apart_sets_whose_names_hold_its_separators()
    {
        var (a, b) = (Guid.NewGuid(), Guid.NewGuid());
        Assert.NotEqual(HostInbox.ClearDigest("acct", [("x", [a]), ("y", [b])]), HostInbox.ClearDigest("acct", [($"x\t{a}\ny", [b])]));
    }

    // #8593 Gdnac: a suspended launch's session (an update stopped its keeper; a new keeper resumes it) is neither discovered nor connected,
    // yet its queued mail is kept for the resume: clear-ended neither lists nor clears it.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void Clear_ended_keeps_a_suspended_launchs_mail()
    {
        using var inbox = new HostInbox(root, () => account, () => now, logged.Add);
        var store = inbox.OrCreate()!;
        var suspended = Guid.NewGuid().ToString("D");
        Assert.Null(store.Adopt(Guid.NewGuid(), Guid.NewGuid(), suspended));
        foreach (var s in new[] { suspended, "gone" }) { Assert.Null(Admit(store, s).Refused); }
        var preview = System.Text.Json.JsonSerializer.SerializeToElement(inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(new { }), _ => false));
        Assert.Equal(1, preview.GetProperty("ops").GetInt32());
        inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(new { apply = true, expect = preview.GetProperty("expect").GetString() }), _ => false);
        Assert.Equal(new (string, int)[] { (suspended, 1) }, store.HeldSessions());
    }

    // #8593 review (GyOxk): a connected keeper's session is named from the store being cleared, so it is kept, and nothing reopens it.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void Clear_ended_keeps_a_connected_keepers_session_named_in_the_store_being_cleared()
    {
        using var inbox = new HostInbox(root, () => account, () => now, logged.Add);
        var store = inbox.OrCreate()!;
        var (request, nonce, named) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"));
        Assert.Null(store.BeginLaunch(request, nonce));
        Assert.Null(store.Register(request, nonce, "keeper"));
        Assert.Null(store.NameSession(request, "keeper", named));
        foreach (var s in new[] { named, "gone" }) { Assert.Null(Admit(store, s).Refused); }
        var preview = System.Text.Json.JsonSerializer.SerializeToElement(inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(new { }), _ => false, () => [request]));
        Assert.Equal(1, preview.GetProperty("ops").GetInt32());
        inbox.ClearEnded(System.Text.Json.JsonSerializer.SerializeToElement(new { apply = true, expect = preview.GetProperty("expect").GetString() }), _ => false, () => [request]);
        Assert.Equal(new (string, int)[] { (named, 1) }, store.HeldSessions());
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
        // Urgent either way: the keeper sweeps urgent first, so an owner's (urgent) reply never runs before the launch's instructions.
        Assert.Equal(AgentBridge.Inbox.Contract.MessageClass.Urgent, inbox.OrCreate()!.Load(launch)!.Fields.Class);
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

    // N7c1 part 2 (#9730): an approval answer is addressed by the tool call the host read for it (PermissionQuestionId of the session and
    // that call), never the form id of its card id; one carrying no tool call (as after a host restart) finds no open question and is busy.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task An_approval_answer_is_addressed_by_its_tool_call_and_one_without_a_tool_call_is_never_admitted()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
        var epoch = Guid.NewGuid();
        var questions = new KeeperQuestions();
        delivery.OpenQuestion = questions.Find;
        var permission = AgentBridge.Inbox.Adapters.Copilot.CopilotAcpAdapter.PermissionQuestionId("s1", "toolu_7");
        questions.Open("s1", permission, epoch, "acp-turn-3");
        var request = new AnswerRequest
        {
            Id = "s1", Question = "r7#d1", Request = Guid.NewGuid().ToString(),
            Fields = new Dictionary<string, System.Text.Json.JsonElement> { ["decision"] = System.Text.Json.JsonSerializer.SerializeToElement("approve") },
        };

        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, "inbox:question-not-open"), await delivery.AnswerAsync(request, "phone", default));
        Assert.Equal(new AnswerResult(AnswerOutcome.Busy, "inbox:question-not-open"), await delivery.AnswerAsync(request with { ToolCall = "toolu_8" }, "phone", default));
        Assert.Empty(inbox.OrCreate()!.Outbox(0));

        Assert.Equal(AnswerOutcome.Queued, (await delivery.AnswerAsync(request with { ToolCall = "toolu_7" }, "phone", default)).Outcome);
        var sent = inbox.OrCreate()!.Load(Guid.Parse(request.Request))!;
        Assert.Equal((Verb.Answer, (Guid?)permission, "acp-turn-3"), (sent.Fields.Verb, sent.Fields.QuestionId, sent.Fields.ExpectedTurnId));
        Assert.Equal("""{"decision":"approve"}""", System.Text.Encoding.UTF8.GetString(sent.Fields.Payload.Span));
    }

    // Q43 on #10796: a launch already answered Started, so nobody retries its first prompt; a hand-over starting before the prompt is appended
    // must not leave it busy until the host exits. It is appended, and its keeper is not woken (it drains the inbox on its own timer).
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_launchs_first_prompt_is_still_appended_by_a_host_handing_over_without_a_wake()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var launch = Guid.NewGuid();
        delivery.Hold(launch, "hello", "phone");
        delivery.Leaving = () => true;

        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);
        Assert.Single(inbox.OrCreate()!.Outbox(0));
        Assert.Empty(woken);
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
        // Default caps fit 127 new sessions at once and held prompts are summed (#8585), so the store has room for MaxHeld here: this tests MaxHeld.
        var d = StoreLimits.Default;
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = d with { Payload = 2 * d.Payload, Metadata = 2 * d.Metadata, Db = 2 * d.Db } };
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

    // #9860 review: a refused or failed launch's hold is let go when the launcher says so (ReleaseFirstPrompt), not after HeldFor, so it
    // stops taking a place under MaxHeld and the store's room; the launcher can tell whether a launch is held (FirstPromptHeld).
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_released_first_prompt_frees_its_place_at_once_and_is_never_delivered()
    {
        var d = StoreLimits.Default;
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = d with { Payload = 2 * d.Payload, Metadata = 2 * d.Metadata, Db = 2 * d.Db } };
        using var delivery = Open(inbox, "s1");
        var launches = Enumerable.Range(0, HostInboxDelivery.MaxHeld).Select(_ => Guid.NewGuid()).ToList();
        Assert.All(launches, launch => Assert.True(delivery.Hold(launch, "go", "phone")));
        Assert.False(delivery.Hold(Guid.NewGuid(), "go", "phone"));
        Assert.True(delivery.IsHeld(launches[0]));

        delivery.Release(launches[0]);
        Assert.False(delivery.IsHeld(launches[0]));
        Assert.True(delivery.Hold(Guid.NewGuid(), "go", "phone"));
        Assert.Null(await delivery.DeliverFirstPromptAsync(launches[0], "s1", default));
        delivery.Release(Guid.NewGuid()); // nothing held: no effect
    }

    // #10727 review (1): an append that throws part way (here its clock; after Admit, its wake or outcome read) may be in the store, so it is
    // never the inbox:unavailable a sender is told took nothing and retries under a new id.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task An_append_that_throws_part_way_is_custody_unknown_never_unavailable()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        Assert.Null(inbox.OrCreate()!.SetOwner("s1", InputOwner.Legacy, InputOwner.Inbox));
        using var delivery = new HostInboxDelivery(inbox, () => account, () => readOnly, (_, _) => Task.FromResult(true),
            () => throw new InvalidOperationException("clock"), logged.Add);

        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:append-unknown"), await delivery.ReplyAsync(Reply(), "phone", default));
        Assert.Contains(logged, line => line.Contains("did not complete", StringComparison.Ordinal));
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_is_appended_and_wakes_the_keeper_and_signed_out_read_only_or_not_inbox_owned_it_takes_no_custody()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");

        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(Reply(), "phone", default)).Outcome);
        Assert.Equal(["s1"], woken);

        Assert.Equal(new ReplyResult(AnswerOutcome.Unconfirmed, "inbox:not-owned"), await delivery.ReplyAsync(Reply("legacy"), "phone", default));
        readOnly = "read-only for now";
        Assert.Equal(new ReplyResult(AnswerOutcome.Refused, "read-only for now"), await delivery.ReplyAsync(Reply(), "phone", default));
        readOnly = null;
        account = null;
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:unavailable"), await delivery.ReplyAsync(Reply(), "phone", default));
        account = "acct";
        Assert.Single(inbox.OrCreate()!.Outbox(0));
        Assert.Equal(["s1"], woken);
    }

    // #10727 review: ownership is read before the store finds a request it already took, so a session that left the inbox is unconfirmed,
    // never a not-owned busy that its sender would vouch nothingSent and resend: a replay of a reply taken before the flip may be queued.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_replay_of_a_taken_reply_to_a_session_no_longer_inbox_owned_is_unconfirmed_not_busy()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var delivery = Open(inbox, "s1");
        var taken = Reply();
        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(taken, "phone", default)).Outcome);
        Assert.Null(inbox.OrCreate()!.SetOwner("s1", InputOwner.Inbox, InputOwner.Legacy));

        Assert.Equal(new ReplyResult(AnswerOutcome.Unconfirmed, "inbox:not-owned"), await delivery.ReplyAsync(taken, "phone", default));
        Assert.Single(inbox.OrCreate()!.Outbox(0));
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

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_behind_a_busy_first_prompt_is_busy_and_takes_nothing()
    {
        using var inbox = new HostInbox(root, () => account, () => now) { Limits = StoreLimits.Default with { SessionBytes = 4096 } };
        using var delivery = Open(inbox);
        var (launch, nonce, session, store) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid().ToString("D"), inbox.OrCreate()!);
        Assert.Null(store.BeginLaunch(launch, nonce) ?? store.Register(launch, nonce, "keeper-1") ?? store.NameSession(launch, "keeper-1", session));
        Assert.True(delivery.Hold(launch, new string('x', 8192), "phone"));
        var reply = Reply(session);
        Assert.Equal(new ReplyResult(AnswerOutcome.Busy, "inbox:first-prompt-pending"), await delivery.ReplyAsync(reply, "phone", default));
        Assert.True(store.Outbox(0).Count == 0 && store.Sent(Guid.Parse(reply.Request)) is null);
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

    // A retry is the same mail only when its signed file facts are the same too: other facts under the same ids are not reused from the
    // earlier claim, so the store judges them (here the file already went with the first).
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_retry_with_other_signed_file_facts_is_not_the_earlier_mail()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var files = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        var delivery = Open(inbox, "s1");
        delivery.Attachments = files;
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var id = Upload(files, png, "phone", "shot.png");
        var facts = new AttachmentFacts("shot.png", png.Length, Attachments.Base64Url(SHA256.HashData(png)));
        var mail = Reply() with { Text = "see this", Attachments = [new() { Id = id, Signed = facts }] };

        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(mail, "phone", default)).Outcome);
        Assert.Equal(AnswerOutcome.Queued, (await delivery.ReplyAsync(mail, "phone", default)).Outcome);
        var other = mail with { Attachments = [new() { Id = id, Signed = facts with { Sha256 = Attachments.Base64Url(new byte[32]) } }] };
        Assert.Equal(AnswerOutcome.Refused, (await delivery.ReplyAsync(other, "phone", default)).Outcome);
        Assert.Single(inbox.OrCreate()!.Outbox(0).Select(o => o.Op).Distinct());
    }

    // #8288 row 11: a headless launch's attachments are claimed when its first prompt is held (one not this device's refuses the launch, as
    // a typed launch's does), and staged and appended with that prompt as one inbox prompt, under the launch's request.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_launchs_attachments_are_claimed_when_its_first_prompt_is_held_and_appended_with_it()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var files = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        using var delivery = Open(inbox, "s1");
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        var id = Upload(files, png, "phone", "Screen Shot.png");
        var launch = Guid.NewGuid();
        AttachmentRef[] refs = [new() { Id = id }];

        Assert.Equal("this host does not take attachments", delivery.Hold(launch, "what is this?", "phone", refs));
        delivery.Attachments = files;
        Assert.NotNull(delivery.Hold(launch, "what is this?", "laptop", refs)); // another device's upload is not this one's to send
        Assert.Null(delivery.Hold(launch, "what is this?", "phone", refs));
        Assert.Null(delivery.Hold(launch, "a replay's prompt", "phone", refs)); // a repeat keeps the first hold and its claim

        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launch, "s1", default))!.Outcome);
        Assert.Equal(0, files.Count);
        var body = InboxPrompt.Decode(inbox.OrCreate()!.Load(launch)!.Fields.Payload.Span)!;
        Assert.Equal("what is this?", body.Text);
        var file = Assert.Single(body.Files);
        Assert.Equal("Screen-Shot.png", file.Name);
        Assert.Equal(png, File.ReadAllBytes(file.Path));
        Assert.Empty(logged);
    }

    // A launch never started lets its held attachments go with its prompt, so they can be sent again.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_launch_never_started_releases_its_attachments_with_its_prompt()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var files = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        using var delivery = Open(inbox);
        delivery.Attachments = files;
        AttachmentRef[] refs = [new() { Id = Upload(files, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 9], "phone", "a.png") }];
        Assert.Null(delivery.Hold(Guid.NewGuid(), "go", "phone", refs));
        Assert.NotNull(delivery.Hold(Guid.NewGuid(), "go", "phone", refs)); // claimed by the first

        now += HostInboxDelivery.HeldFor + TimeSpan.FromSeconds(1);
        Assert.Null(delivery.Hold(Guid.NewGuid(), "go", "phone", refs));
    }

    // #10373 review: a launch refused after its attached first prompt was held (Release) gives its attachments' claim back at once, so
    // they can be sent again now, not after HeldFor.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_released_attached_first_prompt_gives_its_attachments_back_at_once()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        using var files = new AttachmentStore(new AttachmentOptions { StagingRoot = staging }, sweep: false);
        using var delivery = Open(inbox);
        delivery.Attachments = files;
        AttachmentRef[] refs = [new() { Id = Upload(files, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 7], "phone", "b.png") }];
        var launch = Guid.NewGuid();
        Assert.Null(delivery.Hold(launch, "go", "phone", refs));
        Assert.NotNull(delivery.Hold(Guid.NewGuid(), "go", "phone", refs)); // claimed by the held launch

        delivery.Release(launch);
        Assert.False(delivery.IsHeld(launch));
        Assert.Null(delivery.Hold(Guid.NewGuid(), "go", "phone", refs));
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