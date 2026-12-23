using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class MailboxActivationTests
{
    async Task ReaderComposition(Func<MailboxDelivery, InboxReadOps, Task> check, Action<InboxReadOps>? beforeOpen = null)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "config.json"), """{"messageDelivery":{"mailbox":"all"}}""");
        var deliveryGate = new DeliveryGate(time);
        var launcher = new LaunchService(deliveryGate, source, null!, console, null!, null!, null!,
            new LaunchServiceOptions { CopilotHome = folder, ClaudeHome = folder, CodexHome = folder });
        using var key = P256KeyPair.Generate();
        var lite = LiteComposition.Create(source, typed, console, () => new() { LaneDelivery = true }, () => true,
            () => "account", launcher, folder, key, logs.Add, gate: deliveryGate);
        using var lane = lite.Composition!;
        await using var pump = lite.Pump!;
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time);
        beforeOpen?.Invoke(lite.Inbox!);
        var mailbox = lane.OpenMailbox!(journal, () => true);
        Assert.NotNull(mailbox);
        using var sweep = mailbox.Sweep;
        await check(mailbox, lite.Inbox!);
    }

    static void RegisterReader(InboxReadOps inbox, LocalChannel channel) =>
        Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(InboxReadOps.HandleRegister(inbox, channel,
            JsonSerializer.SerializeToElement(new { session = S, reader = "inbox-reader v1", verbs = new[] { "read" } }), S, null)));

    void ReadInbox(InboxReadOps inbox, LocalChannel channel) =>
        Assert.Null(InboxReadOps.Handle(inbox, channel, InboxReadOps.Read,
            JsonSerializer.SerializeToElement(new { session = S }), logs.Add).Refused);

    MessageRoute ReaderRoute(MailboxDelivery mailbox, SessionProcess? process = null) =>
        mailbox.Choose(new(Guid.NewGuid(), S, S, new DeliverySender("peer"), "words", "account",
            process ?? source.Process!, time.GetUtcNow())).Route;

    static Task ReaderClosed(InboxReadOps inbox)
    {
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        inbox.Readers.Closed += _ => closed.TrySetResult();
        return closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [WindowsTheory("mailbox reader composition uses Windows process attribution")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_live_mailbox_uses_MCP_registration_and_scopes_its_reads_to_the_last_open_pipe(bool read)
    {
        await ReaderComposition(async (mailbox, inbox) =>
        {
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
            await using var first = ReaderPipe();
            await using var second = ReaderPipe();
            RegisterReader(inbox, first);
            RegisterReader(inbox, second);
            Assert.Equal(MessageRoute.Mailbox, ReaderRoute(mailbox));
            if (read) { ReadInbox(inbox, first); }
            await first.DisposeAsync();
            Assert.Equal(MessageRoute.Mailbox, ReaderRoute(mailbox));
            if (read) { ReadInbox(inbox, second); }
            var closed = ReaderClosed(inbox);
            await second.DisposeAsync();
            await closed;
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
        });
    }

    [WindowsTheory("mailbox reader composition uses Windows process attribution")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_MCP_pipe_with_a_refused_registration_never_creates_CLI_read_proof(bool early)
    {
        await using var pipe = ReaderPipe();
        void Register(InboxReadOps inbox)
        {
            var reply = Assert.IsType<InboxReply>(InboxReadOps.HandleRegister(inbox, pipe,
                JsonSerializer.SerializeToElement(new { session = S, reader = early ? "inbox-reader v1" : "unsupported", verbs = new[] { "read" } }), S, logs.Add));
            Assert.Equal(early ? "unavailable" : "reader", reply.Refused);
        }
        await ReaderComposition(async (mailbox, inbox) =>
        {
            if (!early) { Register(inbox); }
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
            ReadInbox(inbox, pipe);
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
            await pipe.DisposeAsync();
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
        }, beforeOpen: early ? Register : null);
    }

    [WindowsTheory("mailbox reader composition uses Windows process attribution")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_successful_CLI_read_keeps_its_proof_after_the_MCP_pipe_closes(bool readFirst)
    {
        await ReaderComposition(async (mailbox, inbox) =>
        {
            await using var pipe = ReaderPipe();
            await using var cli = ReaderPipe();
            if (readFirst) { ReadInbox(inbox, cli); }
            RegisterReader(inbox, pipe);
            if (!readFirst) { ReadInbox(inbox, cli); }
            ReadInbox(inbox, pipe);
            var closed = ReaderClosed(inbox);
            await pipe.DisposeAsync();
            await closed;
            Assert.Equal(MessageRoute.Mailbox, ReaderRoute(mailbox));
            source.Process = new(42, Started.AddSeconds(1));
            source.Change();
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
        });
    }

    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task A_registered_pipe_does_not_prove_a_replacement_incarnation_or_reprove_the_ended_one()
    {
        await ReaderComposition(async (mailbox, inbox) =>
        {
            await using var pipe = ReaderPipe();
            RegisterReader(inbox, pipe);
            Assert.Equal(MessageRoute.Mailbox, ReaderRoute(mailbox));
            source.Process = new(42, Started.AddSeconds(1));
            source.Change();
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox, new(42, Started)));
        });
    }

    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task Re_registering_after_the_last_pipe_closed_rings_mail_the_drained_pump_left_without_a_new_offer()
    {
        var (lane, pump) = Open(reader: false, held: true); using var owned = lane; await using var pumping = pump;
        var registrations = inbox.Readers;
        var (pasted, closed) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        console.AfterPaste = () => pasted.TrySetResult(); registrations.Closed += _ => closed.TrySetResult();
        var first = ReaderPipe(); registrations.Add(first, new(First, ProvenReaderGate.Capability, ["read"]));
        await Send(lane, pump, "private words");
        Assert.Equal("mailboxed", Assert.Single(journal!.Mailbox(S)).State);
        await first.DisposeAsync(); await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        pump.Start(); await pump.WhenIdleAsync();
        Assert.Empty(console.Sent);
        await using var second = ReaderPipe(); registrations.Add(second, new(First, ProvenReaderGate.Capability, ["read"]));
        await pasted.Task.WaitAsync(TimeSpan.FromSeconds(5)); await pump.WhenIdleAsync();
        Assert.Empty(typed.Sent);
        Assert.Equal<(string, bool)>([(Doorbell.Format(new(0, 1, 1, 1, S))!, false), ("", true)], console.Sent.Select(s => (s.Text, s.Enter)));
    }

    // #6215: the live composition reads recovered owner mail on the owner queue's fence, behind the lane's switch; with no owner
    // queue wired it is held. Passing the Lite fence straight to the mailbox (the unwired form) judges both cases alike.
    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task The_live_mailbox_reads_recovered_owner_mail_on_the_owner_queue_fence()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "config.json"), """{"messageDelivery":{"mailbox":"all"}}""");
        var deliveryGate = new DeliveryGate(time);
        var launcher = new LaunchService(deliveryGate, source, null!, console, null!, null!, null!,
            new LaunchServiceOptions { CopilotHome = folder, ClaudeHome = folder, CodexHome = folder });
        using var key = P256KeyPair.Generate();
        var laneOn = true;
        var lite = LiteComposition.Create(source, typed, console, () => new() { LaneDelivery = laneOn }, () => true,
            () => "account", launcher, folder, key, logs.Add, gate: deliveryGate);
        using var lane = lite.Composition!;
        await using var pump = lite.Pump!;
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time);
        var mailbox = lane.OpenMailbox!(journal, () => true);
        Assert.NotNull(mailbox);
        using var sweep = mailbox.Sweep;
        var reader = lite.Inbox!.Reader!;
        var owned = new DeliveryQueueItem(Guid.NewGuid(), S, S, new DeliverySender("me", Owner: true), "words", "account",
            source.Process!, time.GetUtcNow()) { Owner = new OwnerReplyAuthority("me") };
        Assert.False(reader.Authorized(owned));
        var current = true;
        lane.OwnerRecovery = _ => (() => current, () => false);
        Assert.True(reader.Authorized(owned));
        current = false;
        Assert.False(reader.Authorized(owned));
        current = true; laneOn = false;
        Assert.False(reader.Authorized(owned));
    }

    // QL R11b, #6760: the production fences pin the incarnation that filed a message, so a resume's next judgement dropped its
    // unread reliable mail as revoked. It is the newer incarnation's, judged on that one; mail with a TTL still goes.
    [WindowsTheory("mailbox reader composition uses Windows process attribution")]
    [InlineData("urgent")]
    [InlineData("normal")]
    [InlineData("fyi")]
    public async Task A_resumed_session_keeps_its_unread_reliable_mail_on_the_production_fences(string priority)
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "config.json"), """{"messageDelivery":{"mailbox":"all"}}""");
        var deliveryGate = new DeliveryGate(time);
        var launcher = new LaunchService(deliveryGate, source, null!, console, null!, null!, null!,
            new LaunchServiceOptions { CopilotHome = folder, ClaudeHome = folder, CodexHome = folder });
        using var key = P256KeyPair.Generate();
        var lite = LiteComposition.Create(source, typed, console, () => new() { LaneDelivery = true, Remote = AgentBridge.Host.Core.AgentMessaging.AgentMessagingSettings.OwnAccount, RemoteSet = true, RestrictionsOff = true }, () => true,
            () => "account", launcher, folder, key, logs.Add, gate: deliveryGate);
        using var lane = lite.Composition!;
        await using var pump = lite.Pump!;
        using var journal = new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time);
        var mailbox = lane.OpenMailbox!(journal, () => true)!;
        using var sweep = mailbox.Sweep;
        var store = new MailboxStore(folder, journal, new DeliveryQueueStore(folder), logs.Add, time);
        var filed = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(MailboxAdmission.Queued, store.Accept(filed, "agent", priority));
        mailbox.Authorized(S);
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);

        source.Process = new(43, Started.AddSeconds(1));
        source.Change();
        mailbox.Authorized(S);

        Assert.Equal(priority == "fyi" ? "dropped" : "mailboxed", Assert.Single(journal.Mailbox(S)).State); // only an fyi notice expires (#6415)
        if (priority != "fyi") { Assert.True(lite.Inbox!.Reader!.Authorized(filed)); } // the reader's fence reads it too (#8824 Q17)
    }

    // #8824: a resume judges inherited mail on the production Mailbox wiring: a live person reply keeps its session authority (no Lite
    // grant, here refused), and a sender revocation the rebuilt fence reports latches though its cause clears.
    [Fact]
    public async Task Inherited_mail_keeps_a_person_reply_s_own_authority_and_latches_its_fence_s_revocation()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var authorized = false;
        recovery = _ => (() => authorized, () => !authorized);
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var person = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("person", Owner: true), "person words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(person.Request, S, person.Sender, person.Body, () => true, durable: person, trust: () => true).State);
        authorized = true;
        var agent = await Send(lane, pump, "agent words");
        var filed = journal!.Mailbox(S).Single(e => e.Id == agent);
        Assert.Equal(["mailboxed", "mailboxed"], journal.Mailbox(S).Select(e => e.State));
        source.Process = new(43, Started.AddSeconds(1)); source.Change();
        authorized = false;
        Assert.True(opened!.Authorized(person));
        var item = person with { Request = agent, Sender = new("peer"), Body = "agent words" };
        Assert.False(opened.Authorized(item));
        authorized = true;
        Assert.False(opened.Authorized(item));
    }

    // #8824 Q19 P1: a person reply a resumed incarnation inherits keeps the lane's live switch, as its offer's authority did.
    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task An_inherited_person_reply_is_unreadable_while_the_lane_is_off()
    {
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var person = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("person", Owner: true), "person words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(person.Request, S, person.Sender, person.Body, () => true, durable: person, trust: () => true).State);
        await pump.WhenIdleAsync();
        Assert.Equal("mailboxed", Assert.Single(journal!.Mailbox(S)).State);
        source.Process = new(43, Started.AddSeconds(1)); source.Change();
        Assert.True(opened!.Authorized(person));
        laneOn = false;
        Assert.False(opened.Authorized(person));
        laneOn = true;
        Assert.True(opened.Authorized(person));
    }

    // #8824 review: inherited authority keeps the reader's same-offer rule, so a queue payload replaced after the offer never inherits it.
    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task A_replaced_queue_payload_never_inherits_the_offer_s_authority()
    {
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var person = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("person", Owner: true), "person words", "account", source.Process!, time.GetUtcNow());
        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(person.Request, S, person.Sender, person.Body, () => true, durable: person, trust: () => true).State);
        await pump.WhenIdleAsync();
        source.Process = new(43, Started.AddSeconds(1)); source.Change();
        // A session change wakes the pump (#7784), which reads the queue file: let it settle before the file is replaced.
        await pump.WhenIdleAsync();
        Assert.True(opened!.Authorized(person));
        var queue = new DeliveryQueueStore(folder);
        queue.Remove(person.Request);
        Assert.True(queue.Save(person with { Sender = new("other", Owner: true) }));
        Assert.False(opened.Authorized(person));
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why)
        {
            if (!OperatingSystem.IsWindows()) { Skip = why; }
        }
    }
}
