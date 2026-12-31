using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6399 (F02 slice 1): a cross-machine send is in the sender host's own durable custody before it leaves, and stays there
// until the receiver gives a terminal answer, so a lost acknowledgement or a sender restart no longer loses the request.
public partial class AgentLiteSenderTests
{
    sealed class Custody : ILiteSenderCustody
    {
        public readonly Dictionary<Guid, LiteCustodyItem> Held = [];
        public readonly HashSet<Guid> Idled = [];
        public string? Refuse;
        public bool Hold(LiteCustodyItem item)
        {
            if (Refuse is { } code) { throw new LiteCustodyException(code); }
            // Like the outbox, a held request id never takes another message.
            return Held.TryGetValue(item.Request, out var held) ? held with { At = item.At } != item ? throw new LiteCustodyException(LiteSenderOutbox.Reused) : false : Held.TryAdd(item.Request, item);
        }
        public void Release(Guid request) { Held.Remove(request); Idled.Remove(request); }
        public void Attempting(Guid request) => Idled.Remove(request);
        public void Idle(Guid request) { if (Held.ContainsKey(request)) { Idled.Add(request); } }
        public bool IsIdle(Guid request) => Held.ContainsKey(request) && Idled.Contains(request);
        public bool Holds(Guid request) => Held.ContainsKey(request);
    }

    static AgentLiteSender Custodial(Rig rig, ILiteSenderCustody custody) =>
        new(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => rig.Live, () => rig.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20));

    [WindowsFact("sender custody uses DPAPI")]
    public Task The_host_factory_persists_custody_before_the_link_sends() => HostFactoryCustody(unwritable: false);

    [WindowsFact("sender custody uses DPAPI")]
    public Task The_host_factory_refuses_an_unwritable_outbox_without_calling_the_link() => HostFactoryCustody(unwritable: true);

    static async Task HostFactoryCustody(bool unwritable)
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(profile);
            using var rig = new Rig();
            var credentials = new AgentCredentials(profile, Self, rootAlive: (_, _) => true);
            var token = credentials.Mint(Caller.Session, Caller.LaunchId, Caller.RootPid, Caller.RootStartUtc, AgentProtocol.ScopeReadReply);
            var caller = Assert.IsType<AgentCredential>(credentials.Check(token,
                new ProcessAncestry([new PeerProcess(Caller.RootPid, Caller.RootStartUtc, "agent.exe")], true)).Accepted);
            var folder = Path.Combine(profile, "lite-outbox");
            if (unwritable) { File.WriteAllText(folder, "not a directory"); }
            var request = Guid.NewGuid();
            LiteCustodyItem[] atSend = [];
            rig.Link.Reply = (_, _) =>
            {
                if (Directory.Exists(folder)) { atSend = new LiteSenderOutbox(profile).ReadAll(); }
                return Task.FromResult(new LiteAck("queued", null, request.ToString("D"), 0));
            };

            var sender = AgentLiteSender.ForHost(profile, rig.Mode, rig.Link, credentials, OwnStatic);
            var outcome = await sender.SendAsync(caller, new LiteSendInput(Other, "agent-b2", "factory custody", Request: request.ToString("D")), default);

            Assert.Equal(unwritable ? LiteKind.Refused : LiteKind.Queued, outcome.Kind);
            Assert.Equal(unwritable ? 0 : 1, rig.Link.Opened);
            Assert.Equal(request.ToString("D"), outcome.Request);
            if (unwritable) { Assert.Equal(LiteSenderOutbox.Unwritable, outcome.Code); Assert.True(outcome.NothingSent); }
            else
            {
                var item = Assert.Single(atSend);
                Assert.Equal((request, Other, Account, "agent-b2", caller.Session, "factory custody"),
                    (item.Request, item.Peer, item.Account, item.Session, item.Sender, item.Text));
            }
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [Fact]
    public async Task A_lost_acknowledgement_leaves_the_request_and_its_text_in_sender_custody()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var heldBeforeSending = false;
        // The fake receiver takes the offer and never answers.
        rig.Link.Reply = async (_, ct) => { heldBeforeSending = custody.Held.Count == 1; await Task.Delay(Timeout.Infinite, ct); return null!; };
        var request = Guid.NewGuid();

        var outcome = await Custodial(rig, custody).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello there", Priority: "urgent", Reason: "why", Request: request.ToString("D")), default);

        Assert.Equal(LiteKind.Unconfirmed, outcome.Kind);
        Assert.Equal(request.ToString("D"), outcome.Request);
        Assert.True(heldBeforeSending);
        var item = Assert.Single(custody.Held.Values);
        Assert.Equal((request, Other, Account, "agent-b2", Caller.Session, "hello there", "urgent", "why"),
            (item.Request, item.Peer, item.Account, item.Session, item.Sender, item.Text, item.Priority, item.Reason));
    }

    [Theory]
    [InlineData("delivered", false)]
    [InlineData("refused", true)]
    [InlineData("refused-rate", false)]
    // #10727 review (2): an inbox-busy took nothing (the sender is told nothingSent and retries), so it pins no outbox item; an older
    // receiver says it pending.
    [InlineData("refused-inbox-busy", false)]
    [InlineData("pending-inbox-busy", false)]
    [InlineData("off", false)]
    [InlineData("queued", true)]
    [InlineData("queued-durable", false)]
    [InlineData("lost", true)]
    [InlineData("pending", true)]
    [InlineData("unconfirmed", true)]
    [InlineData("other-request", true)]
    // #6952: an agent's send that never left because its host is offline stays held for resend (answered pending).
    [InlineData("offline", true)]
    public async Task Only_a_terminal_answer_or_a_send_that_never_left_releases_custody(string answer, bool held)
    {
        using var rig = new Rig();
        var custody = new Custody();
        rig.Link.Reply = (_, _) =>
        {
            var id = custody.Held.Keys.Single().ToString("D");
            return answer switch
            {
                "offline" => throw new LitePeerOfflineException("gone"),
                // A transport failure after the offer left is a lost acknowledgement: the receiver may have typed or queued it.
                "lost" => throw new IOException("channel lost"),
                // Only the receiver's journaled queue (A2) takes custody over; Claude's own memory-only queue answers queued without it.
                "queued-durable" => Task.FromResult(new LiteAck("queued", null, id, 0, Durable: true)),
                "other-request" => Task.FromResult(new LiteAck("delivered", null, Guid.NewGuid().ToString("D"), 0)),
                // A busy refusal may follow typed keys (MayHaveBeenSent); a rate refusal and an off receiver come before any delivery.
                "refused" => Task.FromResult(new LiteAck("refused", "busy", id, 0)),
                "refused-rate" => Task.FromResult(new LiteAck("refused", LiteReceiver.Rate, id, 0)),
                "off" => Task.FromResult(new LiteAck("refused", LiteReceiver.Off, "", 0)),
                "refused-inbox-busy" => Task.FromResult(new LiteAck("refused", LiteDeliver.InboxBusy + "backpressure: session", id, 0)),
                "pending-inbox-busy" => Task.FromResult(new LiteAck("pending", LiteDeliver.InboxBusy + "backpressure: session", id, 0)),
                _ => Task.FromResult(new LiteAck(answer, null, id, 0)),
            };
        };

        var outcome = await Custodial(rig, custody).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);

        Assert.Equal(held, custody.Held.ContainsKey(Guid.Parse(outcome.Request)));
        Assert.Equal(answer switch { "offline" => LiteKind.Pending, "other-request" or "lost" => LiteKind.Unconfirmed, "queued-durable" => LiteKind.Queued, "refused-rate" or "off" or "refused-inbox-busy" or "pending-inbox-busy" => LiteKind.Refused, _ => Enum.Parse<LiteKind>(answer, true) }, outcome.Kind);
    }

    // The receiver's hub writes the ack with ProtocolJson.Options; RelayChannelDelivery reads it with the defaults.
    // "durable": true survives the wire and releases; it is omitted when null, and an older receiver's queued keeps custody.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_durable_queued_survives_the_wire_and_an_older_receivers_queued_keeps_custody(bool durable)
    {
        using var rig = new Rig();
        var custody = new Custody();
        rig.Link.Reply = (_, _) =>
        {
            var id = custody.Held.Keys.Single().ToString("D");
            var wire = JsonSerializer.SerializeToNode(new LiteAck("queued", null, id, 0, Durable: durable ? true : null), ProtocolJson.Options)!.ToJsonString();
            Assert.Equal(durable, wire.Contains("\"durable\":true", StringComparison.Ordinal));
            Assert.Equal(durable, wire.Contains("durable", StringComparison.Ordinal));
            var ack = JsonSerializer.Deserialize<LiteAck>(durable ? wire : $$"""{"status":"queued","code":null,"request":"{{id}}","killEpoch":0}""")!;
            Assert.Equal(durable ? true : (bool?)null, ack.Durable);
            return Task.FromResult(ack);
        };

        var outcome = await Custodial(rig, custody).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);

        Assert.Equal((LiteKind.Queued, !durable), (outcome.Kind, custody.Held.ContainsKey(Guid.Parse(outcome.Request))));
    }
    sealed class Faulting : ILiteDeliver
    {
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => throw new IOException("injector lost mid-typing");
    }

    // The real receiver records a thrown delivery as unconfirmed but answers refused/deliveryFailed: keys may have gone.
    [Fact]
    public async Task A_delivery_fault_the_receiver_reports_as_refused_keeps_custody()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var receiver = new LiteReceiver(new Mode(), new Faulting());
        var channel = new LiteChannel(Self, "host", OwnStatic, Other, Account, true);
        rig.Link.Reply = (req, ct) => receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(req), ct);

        var outcome = await Custodial(rig, custody).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);

        Assert.Equal((LiteKind.Refused, LiteReceiver.DeliveryFailed), (outcome.Kind, outcome.Code));
        Assert.True(custody.Held.ContainsKey(Guid.Parse(outcome.Request)));
    }

    sealed class Blocking : ILiteDeliver, ILiteReplayQuery
    {
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Finish = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) { Entered.TrySetResult(); await Finish.Task; return new(true, null); }
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => Task.FromResult(new LiteDelivery(false, LiteCodes.Busy));
    }

    // A refused reoffer says nothing about the first attempt, which the real receiver may still be typing.
    [Fact]
    public async Task A_refused_concurrent_reoffer_keeps_custody_until_the_first_attempt_is_delivered()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var deliver = new Blocking();
        var receiver = new LiteReceiver(new Mode(), deliver);
        var channel = new LiteChannel(Self, "host", OwnStatic, Other, Account, true);
        rig.Link.Reply = (req, ct) => receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(req), ct);
        var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => true, () => rig.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(20));
        var request = Guid.NewGuid().ToString("D");

        var first = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);
        await deliver.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var reoffer = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);

        Assert.Equal((LiteKind.Refused, LiteCodes.Busy), (reoffer.Kind, reoffer.Code));
        Assert.True(custody.Held.ContainsKey(Guid.Parse(request)));
        deliver.Finish.SetResult();
        Assert.Equal(LiteKind.Delivered, (await first.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        Assert.Empty(custody.Held);
    }

    // A delivered answer to one attempt used to unbind the id while another attempt was still out, so other words could take the id
    // and that attempt's late answer then released them.
    [Fact]
    public async Task A_late_acknowledgement_from_an_earlier_attempt_never_releases_another_operation()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var offers = System.Threading.Channels.Channel.CreateUnbounded<TaskCompletionSource<LiteAck>>();
        rig.Link.Reply = (_, ct) =>
        {
            var answer = new TaskCompletionSource<LiteAck>(TaskCreationOptions.RunContinuationsAsynchronously);
            return offers.Writer.TryWrite(answer) ? answer.Task.WaitAsync(ct) : throw new InvalidOperationException();
        };
        var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, custody), _ => true, () => rig.Signer, OwnStatic, null, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
        var request = Guid.NewGuid().ToString("D");
        Task<LiteOutcome> Send(string text) => sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", text, Request: request), default).WaitAsync(TimeSpan.FromSeconds(10));
        Task<TaskCompletionSource<LiteAck>> Offered() => offers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        var delivered = new LiteAck("delivered", null, request, 0);

        var first = Send("hello");
        var firstOffer = await Offered();
        var second = Send("hello");
        var secondOffer = await Offered();
        firstOffer.SetResult(delivered);
        Assert.Equal(LiteKind.Delivered, (await first).Kind);

        var other = await Send("different words");
        Assert.Equal((LiteKind.Refused, LiteSenderOutbox.Reused, true), (other.Kind, other.Code, other.NothingSent));
        Assert.Equal("hello", custody.Held[Guid.Parse(request)].Text);
        secondOffer.SetResult(delivered);
        Assert.Equal(LiteKind.Delivered, (await second).Kind);
        Assert.Empty(custody.Held);
    }

    // Expiry pruning by another send used to drop an id still in flight, so other words could take it and the old attempt's
    // delivered answer then released them.
    [WindowsFact("sender custody uses DPAPI")]
    public async Task Expiry_never_prunes_a_request_still_in_flight()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var rig = new Rig();
            var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
            var outbox = new LiteSenderOutbox(profile, clock);
            var offers = System.Threading.Channels.Channel.CreateUnbounded<TaskCompletionSource<LiteAck>>();
            rig.Link.Reply = (_, ct) =>
            {
                var answer = new TaskCompletionSource<LiteAck>(TaskCreationOptions.RunContinuationsAsynchronously);
                return offers.Writer.TryWrite(answer) ? answer.Task.WaitAsync(ct) : throw new InvalidOperationException();
            };
            var sender = new AgentLiteSender(rig.Mode, new CustodialLiteLink(rig.Link, outbox, clock), _ => true, () => rig.Signer, OwnStatic, null, TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(20));
            Task<LiteOutcome> Send(string request, string text) => sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", text, Request: request), default).WaitAsync(TimeSpan.FromSeconds(10));
            Task<TaskCompletionSource<LiteAck>> Offered() => offers.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            var request = Guid.NewGuid().ToString("D");

            var first = Send(request, "hello");
            var firstOffer = await Offered();
            clock.Advance(TimeSpan.FromHours(25));
            var unrelated = Guid.NewGuid().ToString("D");
            var next = Send(unrelated, "unrelated");
            (await Offered()).SetResult(new LiteAck("delivered", null, unrelated, 0));
            Assert.Equal(LiteKind.Delivered, (await next).Kind);

            var other = await Send(request, "different words");
            Assert.Equal((LiteKind.Refused, LiteSenderOutbox.Reused, true), (other.Kind, other.Code, other.NothingSent));
            Assert.Equal("hello", Assert.Single(outbox.ReadAll()).Text);
            firstOffer.SetResult(new LiteAck("delivered", null, request, 0));
            Assert.Equal(LiteKind.Delivered, (await first).Kind);
            Assert.Empty(new LiteSenderOutbox(profile, clock).ReadAll());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [Fact]
    public async Task A_retry_that_never_leaves_keeps_custody_an_earlier_attempt_may_still_need()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var sender = Custodial(rig, custody);
        var request = Guid.NewGuid().ToString("D");
        rig.Link.Reply = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null!; };
        await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);
        rig.Link.Reply = (_, _) => throw new LitePeerOfflineException("gone");

        var retry = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);

        // #6952: the earlier attempt may have arrived, so this one is unconfirmed, never undeliverable (which would invite a fallback).
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.OfflineKept), (retry.Kind, retry.Code));
        Assert.True(custody.Held.ContainsKey(Guid.Parse(request)));
    }

    [Fact]
    public async Task Custody_that_cannot_be_written_refuses_before_anything_leaves()
    {
        using var rig = new Rig();
        var custody = new Custody { Refuse = LiteSenderOutbox.Full };
        var request = Guid.NewGuid().ToString("D");

        var outcome = await Custodial(rig, custody).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);

        Assert.Equal((LiteKind.Refused, LiteSenderOutbox.Full, request, true), (outcome.Kind, outcome.Code, outcome.Request, outcome.NothingSent));
        Assert.Equal(0, rig.Link.Opened);

        // The same-host fast path does not cross the relay and takes no custody, so it still goes.
        var local = Guid.NewGuid().ToString("D");
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, local, 0));
        Assert.Equal(LiteKind.Delivered, (await Custodial(rig, custody).SendAsync(Caller, new LiteSendInput(Self, "agent-b2", "hello", Request: local), default)).Kind);
        Assert.Equal(1, rig.Link.Opened);
    }

    [Theory]
    [InlineData("offline", true)] // every attempt offline: held for resend (#6952)
    [InlineData("refused-rate", false)]
    [InlineData("refused-busy", true)]
    public async Task Overlapping_attempts_that_never_left_release_the_custody_they_took(string second, bool held)
    {
        using var rig = new Rig();
        var custody = new Custody();
        var sender = Custodial(rig, custody);
        var request = Guid.NewGuid().ToString("D");
        var entered = new TaskCompletionSource();
        var gate = new TaskCompletionSource();
        rig.Link.Reply = async (_, _) => { entered.SetResult(); await gate.Task; throw new LitePeerOfflineException("gone"); };
        var first = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);
        await entered.Task;
        rig.Link.Reply = (_, _) => second switch
        {
            "offline" => throw new LitePeerOfflineException("gone"),
            "refused-rate" => Task.FromResult(new LiteAck("refused", LiteReceiver.Rate, request, 0)),
            _ => Task.FromResult(new LiteAck("refused", "busy", request, 0)),
        };

        await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);
        gate.SetResult();
        await first;

        Assert.Equal(held, custody.Held.ContainsKey(Guid.Parse(request)));
    }

    [WindowsFact("sender custody uses DPAPI")]
    public void The_outbox_survives_a_restart_protected_and_never_rebinds_a_request_to_other_text()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "private custody words", "normal", null, null, DateTimeOffset.UnixEpoch);
            var outbox = new LiteSenderOutbox(profile);
            outbox.Hold(item);
            outbox.Hold(item with { At = item.At.AddMinutes(1) });
            var file = Assert.Single(Directory.GetFiles(Path.Combine(profile, "lite-outbox")));
            Assert.DoesNotContain(item.Text, Encoding.UTF8.GetString(File.ReadAllBytes(file)));

            var restarted = new LiteSenderOutbox(profile);
            Assert.Equal(item, Assert.Single(restarted.ReadAll()));
            Assert.Equal(LiteSenderOutbox.Reused, Assert.Throws<LiteCustodyException>(() => restarted.Hold(item with { Text = "different words" })).Code);
            restarted.Release(item.Request);
            Assert.Empty(new LiteSenderOutbox(profile).ReadAll());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [WindowsFact("sender custody uses DPAPI")] public void Custody_fails_closed_until_new_directory_links_and_publication_are_synced()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var profile = Path.Combine(root, "profile"); var folder = Path.Combine(profile, "lite-outbox");
            var item = new LiteCustodyItem(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "words", "normal", null, null, DateTimeOffset.UtcNow);
            var synced = new List<string>(); var failAt = profile;
            var outbox = new LiteSenderOutbox(profile, sync: dir => { synced.Add(dir); if (dir == failAt) { throw new IOException("sync failed"); } });
            Assert.Equal(LiteSenderOutbox.Unwritable, Assert.Throws<LiteCustodyException>(() => outbox.Hold(item)).Code);
            failAt = folder; synced.Clear();
            Assert.Equal(LiteSenderOutbox.Unwritable, Assert.Throws<LiteCustodyException>(() => outbox.Hold(item)).Code);
            Assert.Equal(new[] { profile, root, folder }, synced);
            failAt = ""; synced.Clear();
            Assert.False(outbox.Hold(item)); Assert.Equal(new[] { folder }, synced);
            outbox.Release(item.Request); File.WriteAllText(Path.Combine(folder, item.Request.ToString("N") + ".bin"), "collision");
            Assert.Equal(LiteSenderOutbox.Unwritable, Assert.Throws<LiteCustodyException>(() => new LiteSenderOutbox(profile).Hold(item)).Code);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }
    [WindowsFact("sender custody uses DPAPI")]
    public void The_outbox_stays_full_after_a_day_until_custody_is_explicitly_released()
    {
        var profile = Path.Combine(Path.GetTempPath(), "ab-outbox-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clock = new FakeTimeProvider(DateTimeOffset.UnixEpoch.AddDays(1));
            LiteCustodyItem Item() => new(Guid.NewGuid(), Other, Account, "agent-b2", "agent-a1", "words", "normal", null, null, clock.GetUtcNow());
            var outbox = new LiteSenderOutbox(profile, clock, maxItems: 2);
            var first = Item();
            outbox.Hold(first);
            clock.Advance(TimeSpan.FromHours(1));
            var newer = Item();
            outbox.Hold(newer);
            Assert.Equal(LiteSenderOutbox.Full, Assert.Throws<LiteCustodyException>(() => outbox.Hold(Item())).Code);

            clock.Advance(TimeSpan.FromHours(24));
            var third = Item();
            Assert.Equal(LiteSenderOutbox.Full, Assert.Throws<LiteCustodyException>(() => outbox.Hold(third)).Code);
            Assert.Equal(new[] { first.Request, newer.Request }.Order(), new LiteSenderOutbox(profile, clock).ReadAll().Select(i => i.Request).Order());
            outbox.Release(first.Request);
            outbox.Hold(third);
            Assert.Equal(new[] { newer.Request, third.Request }.Order(), new LiteSenderOutbox(profile, clock).ReadAll().Select(i => i.Request).Order());
        }
        finally { if (Directory.Exists(profile)) { Directory.Delete(profile, true); } }
    }

    [Fact]
    public async Task A_send_that_fails_after_leaving_still_names_the_callers_request_id()
    {
        var request = Guid.NewGuid().ToString("D");
        using var output = new StringWriter();
        using var error = new StringWriter();
        string[] args = ["send", "--machine", new string('3', 32), "--session", "agent_bridge_0123456789abcdef", "--text", "hello", "--request-id", request];

        var exit = await SendCommands.RunAsync(args, "unused", output, error, "fixture-credential",
            (op, _) => op == LiteAgentSend.Op ? throw new TimeoutException("lost") : Task.FromResult(JsonSerializer.SerializeToElement(new { })));

        Assert.Equal(2, exit);
        using var reply = JsonDocument.Parse(output.ToString());
        Assert.Equal(("unconfirmed", request), (reply.RootElement.GetProperty("outcome").GetString(), reply.RootElement.GetProperty("request").GetString()));
    }
}
