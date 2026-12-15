using System.Text;
using AgentBridge.Host;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

// L5 activation cut 2 and the inbox side of L3c-2: a reply, lane mail and a launch's first prompt to an inbox-owned session are one append
// each to the signed-in account's store, and the session's keeper is woken; nothing is typed.
public sealed class HostInboxDeliveryTests : IDisposable
{
    readonly string root = Path.Combine(AppContext.BaseDirectory, "host-inbox-delivery-tests", Guid.NewGuid().ToString("N"));
    readonly List<string> woken = [];
    readonly List<string> logged = [];
    DateTimeOffset now = new(2026, 12, 14, 3, 0, 0, TimeSpan.Zero);
    string? account = "acct";
    string? readOnly;

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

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
        var delivery = Open(inbox, "s1");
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

    // The prompt belongs to the account it launched under: signed out or signed in as another, it waits (busy) and goes nowhere else.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_first_prompt_waits_for_its_own_account_and_a_launch_with_none_held_appends_nothing()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");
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
        var delivery = Open(inbox, "s1");
        var refused = Guid.NewGuid();
        delivery.Hold(refused, "never started", "phone");
        now += HostInboxDelivery.HeldFor + TimeSpan.FromSeconds(1);
        var launches = Enumerable.Range(0, HostInboxDelivery.MaxHeld + 1).Select(_ => Guid.NewGuid()).ToList();
        foreach (var launch in launches) { delivery.Hold(launch, "go", "phone"); }

        Assert.Null(await delivery.DeliverFirstPromptAsync(refused, "s1", default));
        Assert.Null(await delivery.DeliverFirstPromptAsync(launches[^1], "s1", default));
        Assert.Equal(AnswerOutcome.Queued, (await delivery.DeliverFirstPromptAsync(launches[0], "s1", default))!.Outcome);
        Assert.Contains(logged, line => line.Contains("was not held", StringComparison.Ordinal));
    }

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public async Task A_reply_is_appended_and_wakes_the_keeper_and_signed_out_read_only_or_not_inbox_owned_it_takes_no_custody()
    {
        using var inbox = new HostInbox(root, () => account, () => now);
        var delivery = Open(inbox, "s1");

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
        var delivery = Open(inbox);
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
}