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

    // #7699: the host asks a waiting MCP server to register once more, at most once for each incarnation it can now bind to.
    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task A_pipe_refused_before_the_mailbox_opens_is_signalled_once_to_register_again()
    {
        var wire = new EventWire();
        await using var pipe = InboxReaderRegistrationTests.Pipe(new([new PeerProcess(42, Started, "node.exe")], true), wire);
        await ReaderComposition(async (mailbox, inbox) =>
        {
            Assert.True(SpinWait.SpinUntil(() => wire.Events(InboxReadOps.Register) == 1, TimeSpan.FromSeconds(5)));
            source.Change();
            RegisterReader(inbox, pipe);
            Assert.Equal(MessageRoute.Mailbox, ReaderRoute(mailbox));
            source.Change();
            await Task.Delay(200);
            Assert.Equal(1, wire.Events(InboxReadOps.Register));
        }, beforeOpen: inbox => Assert.Equal("unavailable", Assert.IsType<InboxReply>(InboxReadOps.HandleRegister(inbox, pipe,
            JsonSerializer.SerializeToElement(new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }), S, logs.Add)).Refused));
    }

    [WindowsFact("mailbox reader composition uses Windows process attribution")]
    public async Task A_duplicate_register_on_a_live_proof_is_a_no_op_and_a_lost_proof_is_signalled_then_rebound()
    {
        var wire = new EventWire();
        await using var pipe = InboxReaderRegistrationTests.Pipe(new([new PeerProcess(42, Started, "node.exe")], true), wire);
        InboxReadOps lite = null!;
        object Register() => InboxReadOps.HandleRegister(lite, pipe,
            JsonSerializer.SerializeToElement(new { session = S, reader = ProvenReaderGate.Capability, verbs = new[] { "read" } }), S, logs.Add);
        await ReaderComposition(async (mailbox, inbox) =>
        {
            lite = inbox;
            Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(Register()));
            var bound = logs.Count(l => l.StartsWith("inbox reader registered", StringComparison.Ordinal));
            // An unreadable ancestry would refuse a fresh bind: this acknowledgement proves none was attempted.
            typeof(LocalChannel).GetProperty(nameof(LocalChannel.Peer))!.SetValue(pipe, new PipePeer(int.MaxValue, "fixture", false, "agent") { Ancestry = ProcessAncestry.Unknown });
            Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(Register()));
            Assert.Equal(bound, logs.Count(l => l.StartsWith("inbox reader registered", StringComparison.Ordinal)));
            typeof(LocalChannel).GetProperty(nameof(LocalChannel.Peer))!.SetValue(pipe, new PipePeer(int.MaxValue, "fixture", false, "agent") { Ancestry = new([new PeerProcess(42, Started, "node.exe")], true) });

            var process = source.Process;
            source.Process = null; source.Change();
            source.Process = process; source.Change();
            Assert.True(SpinWait.SpinUntil(() => wire.Events(InboxReadOps.Register) == 1, TimeSpan.FromSeconds(5)));
            Assert.Equal(MessageRoute.Typed, ReaderRoute(mailbox));
            Assert.Equal("""{"registered":true}""", JsonSerializer.Serialize(Register()));
            Assert.Equal(bound + 1, logs.Count(l => l.StartsWith("inbox reader registered", StringComparison.Ordinal)));
            Assert.Equal(MessageRoute.Mailbox, ReaderRoute(mailbox));
        });
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why)
        {
            if (!OperatingSystem.IsWindows()) { Skip = why; }
        }
    }
}
