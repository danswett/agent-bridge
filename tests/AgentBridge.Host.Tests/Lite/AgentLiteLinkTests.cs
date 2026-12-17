using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using Xunit;

public partial class AgentLiteSenderTests
{
    // #7833: an unanswered or refused handshake reached a remote launch as "unconfirmed", though nothing had been sent.
    public static TheoryData<Exception> OpenFaults => new()
    {
        new TimeoutException("the peer did not answer"), new InvalidOperationException("handshake refused"),
        new System.Security.Cryptography.CryptographicException("bad handshake"), new IOException("peer is not connected"),
        new OperationCanceledException("the hub closed"),
    };

    [Theory, MemberData(nameof(OpenFaults))]
    public async Task A_request_whose_channel_never_opened_reads_as_the_peer_offline_whatever_the_fault(Exception fault)
    {
        var offline = await Assert.ThrowsAsync<LitePeerOfflineException>(() => RelayLiteLink.OpenedForRequestAsync(Task.FromException<int>(fault)));

        Assert.Equal(fault.Message, offline.Message);
        Assert.Equal(42, await RelayLiteLink.OpenedForRequestAsync(Task.FromResult(42)));
    }

    [Fact]
    public async Task An_opened_link_sends_once_and_closes_before_returning_the_acknowledgement()
    {
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ack = new LiteAck("delivered", null, "request", 0);
        var sends = 0;
        var closes = 0;
        var sending = RelayLiteLink.SendAfterOpenAsync(opening.Task, channel =>
        {
            Assert.Equal(42, channel);
            sends++;
            return Task.FromResult(ack);
        }, async channel =>
        {
            Assert.Equal(42, channel);
            closes++;
            closeEntered.SetResult();
            await closing.Task;
        }, default);
        try
        {
            Assert.False(sending.IsCompleted);
            Assert.Equal(0, sends);
            opening.SetResult(42);
            await closeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(sending.IsCompleted);
            closing.SetResult();
            Assert.Same(ack, await sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal((1, 1), (sends, closes));
        }
        finally { opening.TrySetResult(42); closing.TrySetResult(); }
    }

    // A receipt lookup watches the mode like a send: switched off while a probe's channel is opening, the probe closes without sending.
    [Fact]
    public async Task A_lookup_switched_off_while_its_probe_opens_closes_without_sending()
    {
        using var r = new Rig();
        var probeOpening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var probeEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0; var probesSent = 0;
        r.Link.Reply = (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) == 1) { throw new IOException("channel lost"); }
            probeEntered.TrySetResult();
            return RelayLiteLink.SendAfterOpenAsync(probeOpening.Task, _ => { probesSent++; return Task.FromResult(new LiteAck("receipt", "delivered", "", 0)); },
                _ => { closed.TrySetResult(); return Task.CompletedTask; }, ct);
        };
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1))
        { LookupWait = TimeSpan.FromSeconds(30), LookupGap = TimeSpan.FromMilliseconds(10) };
        var sending = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        await probeEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        r.Mode.On = false;
        var result = await sending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (result.Kind, result.Code));
        probeOpening.TrySetResult(42);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, probesSent);
    }

    // P1 (#7458): a reused id with edited text whose refusal was lost must not borrow the earlier message's outcome. A receipt is
    // believed only when it carries this text's digest; another body's, or none, leaves the send unconfirmed.
    [Theory]
    [InlineData("same", LiteKind.Delivered)]
    [InlineData("other", LiteKind.Unconfirmed)]
    [InlineData("none", LiteKind.Unconfirmed)]
    public async Task A_lookup_believes_a_receipt_only_for_this_texts_digest(string digest, LiteKind expected)
    {
        using var r = new Rig();
        const string request = "7458aaaa-0000-4000-8000-000000000001";
        var calls = 0;
        r.Link.Reply = (_, _) => Interlocked.Increment(ref calls) == 1 ? throw new IOException("channel lost")
            : Task.FromResult(new LiteAck("receipt", "delivered", request, 0)
            { DataSha256 = digest switch { "same" => EnvelopeBody.HashOf("edited"u8), "other" => EnvelopeBody.HashOf("hello"u8), _ => null } });
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1))
        { LookupGap = TimeSpan.FromMilliseconds(10) };
        var result = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "edited", Request: request), default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expected, result.Kind);
        Assert.Equal(2, calls);
    }

    // agent.receipt asks later under the same rule (#7468 on #7458's P1): delivered or queued is told only with the digest of the text
    // that send sealed. Another body's, or none, is neither proved nor denied; what claims no success (unconfirmed) needs no digest.
    [Theory]
    [InlineData("delivered", "same", "delivered", null)]
    [InlineData("queued", "same", "queued", null)]
    [InlineData("delivered", "other", "unknown", "lookup:unproven:delivered")]
    [InlineData("queued", "none", "unknown", "lookup:unproven:queued")]
    [InlineData("unconfirmed", "none", "unconfirmed", null)]
    public async Task A_later_receipt_tells_success_only_for_the_text_that_send_sealed(string held, string digest, string outcome, string? code)
    {
        using var r = new Rig();
        const string request = "7468aaaa-0000-4000-8000-000000000001";
        var calls = 0;
        r.Link.Reply = (_, _) => Interlocked.Increment(ref calls) <= 4 ? throw new IOException("channel lost")
            : Task.FromResult(new LiteAck("receipt", held, request, 0)
            { DataSha256 = digest switch { "same" => EnvelopeBody.HashOf("edited"u8), "other" => EnvelopeBody.HashOf("hello"u8), _ => null } });
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1))
        { LookupGap = TimeSpan.FromMilliseconds(10) };
        // The send and its three lookups all lose the channel: told unconfirmed, and remembered without its text.
        Assert.Equal(LiteKind.Unconfirmed, (await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "edited", Request: request), default).WaitAsync(TimeSpan.FromSeconds(5))).Kind);

        var reply = await sender.ReceiptAsync(Caller, request, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((outcome, code, request), (reply!.Outcome, reply.Code, reply.Request));
        Assert.Equal(5, calls);
    }

    // The owner's case (Dec 16): a message to a busy session is answered "queued" at once and typed, or stopped, long after. Its
    // sender can now ask what it became; before, only a send told unconfirmed was remembered, and a queued one was unknownRequest.
    [Theory]
    [InlineData("queued", "delivered", true, "delivered", null)]
    [InlineData("queued", "unconfirmed", false, "unconfirmed", null)]
    [InlineData("queued", "queued", false, "unknown", "lookup:unproven:queued")]
    [InlineData("pending", "delivered", true, "delivered", null)]
    public async Task A_send_the_receiver_took_but_had_not_delivered_can_be_asked_about_later(string told, string became, bool digest, string outcome, string? code)
    {
        using var r = new Rig();
        const string request = "7947aaaa-0000-4000-8000-000000000001";
        var calls = 0;
        r.Link.Reply = (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
            ? new LiteAck(told, "accepted; typing at next safe point", request, 0)
            : new LiteAck("receipt", became, request, 0) { DataSha256 = digest ? EnvelopeBody.HashOf("hello"u8) : null });
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1));
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(told == "queued" ? LiteKind.Queued : LiteKind.Pending, sent.Kind);
        // Told at once and nothing asked on its own: the one message so far is the send.
        Assert.Equal(1, calls);

        var reply = await sender.ReceiptAsync(Caller, request, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal((outcome, code, request), (reply!.Outcome, reply.Code, reply.Request));
        Assert.Equal(2, calls);
        // Another credential's ask about the same id learns nothing, as for an unconfirmed send.
        Assert.Null(await sender.ReceiptAsync(Caller with { Id = "another-credential" }, request, default));
    }

    // A send told delivered has its answer already: nothing is kept for it, and an ask about it is an unknown request.
    [Fact]
    public async Task A_delivered_send_is_not_remembered()
    {
        using var r = new Rig();
        const string request = "7947aaaa-0000-4000-8000-000000000002";
        r.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request, 0));
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1));
        Assert.Equal(LiteKind.Delivered, (await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default).WaitAsync(TimeSpan.FromSeconds(5))).Kind);
        Assert.Null(await sender.ReceiptAsync(Caller, request, default));
    }

    // A reply send's receipt carries no reply marker, so even a matching digest proves nothing of it: asked later, it is unproven.
    [Fact]
    public async Task A_later_receipt_for_a_reply_send_is_never_told_delivered()
    {
        using var r = new Rig();
        const string request = "7468aaaa-0000-4000-8000-000000000002";
        var calls = 0;
        r.Link.Reply = (_, _) => Interlocked.Increment(ref calls) == 1 ? throw new IOException("channel lost")
            : Task.FromResult(new LiteAck("receipt", "delivered", request, 0) { DataSha256 = EnvelopeBody.HashOf("hello"u8) });
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1));
        var caller = Caller with { Kind = "session", Session = "11111111-2222-4333-8444-555555555555" };
        Assert.Equal(LiteKind.Unconfirmed, (await sender.SendAsync(caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request, ReplyTo: Guid.NewGuid()), default).WaitAsync(TimeSpan.FromSeconds(5))).Kind);

        var reply = await sender.ReceiptAsync(caller, request, default).WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(("unknown", "lookup:unproven:delivered"), (reply!.Outcome, reply.Code));
    }

    // A receipt carries no reply marker, so a lost reply ack is not looked up: it stays unconfirmed and nothing more is sent.
    [Fact]
    public async Task A_lost_reply_ack_is_not_looked_up()
    {
        using var r = new Rig();
        var calls = 0;
        r.Link.Reply = (_, _) => { Interlocked.Increment(ref calls); throw new IOException("channel lost"); };
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1))
        { LookupGap = TimeSpan.FromMilliseconds(10) };
        var caller = Caller with { Kind = "session", Session = "11111111-2222-4333-8444-555555555555" };
        var result = await sender.SendAsync(caller, new LiteSendInput(Other, "agent-b2", "hello", ReplyTo: Guid.NewGuid()), default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(LiteKind.Unconfirmed, result.Kind);
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("caller")]
    [InlineData("timeout")]
    [InlineData("off")]
    public async Task Cancelling_an_opening_link_returns_promptly_then_closes_without_sending(string reason)
    {
        using var r = new Rig();
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sends = 0;
        var closes = 0;
        r.Link.Reply = (_, ct) =>
        {
            entered.SetResult();
            return RelayLiteLink.SendAfterOpenAsync(opening.Task, _ =>
            {
                sends++;
                return Task.FromResult(new LiteAck("delivered", null, "", 0));
            }, _ => { closes++; closed.SetResult(); return Task.CompletedTask; }, ct);
        };
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null,
            reason == "timeout" ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1)) { LookupGap = TimeSpan.FromMilliseconds(10) };
        var sending = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reason == "caller") { caller.Cancel(); }
            if (reason == "off") { r.Mode.On = false; }
            if (reason == "caller")
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                var result = await sending.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(LiteKind.Unconfirmed, result.Kind);
                Assert.Equal(reason == "off" ? AgentLiteSender.ModeSwitchedOff : AgentLiteSender.TimedOut, result.Code);
            }
            Assert.False(opening.Task.IsCompleted);
            Assert.Equal((0, 0), (sends, closes));
        }
        finally
        {
            caller.Cancel();
            opening.TrySetResult(42);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal((0, 1), (sends, closes));
        // A timeout is looked up (each probe opens the link again, and none sends here); a caller's cancel or the mode going off is not.
        Assert.Equal(reason == "timeout" ? 1 + sender.LookupTries : 1, r.Link.Opened);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_cancelled_send_observes_the_exact_later_open_or_close_failure(bool failOpen)
    {
        using var r = new Rig();
        using var caller = new CancellationTokenSource();
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<AggregateException>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("late transport failure");
        var sends = 0;
        var closes = 0;
        r.Link.Reply = (_, ct) => RelayLiteLink.SendAfterOpenAsync(opening.Task, _ =>
        {
            sends++;
            return Task.FromResult(new LiteAck("delivered", null, "", 0));
        }, _ => { closes++; return Task.FromException(failure); }, ct, e => observed.TrySetResult(e));
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => true, () => r.Signer, OwnStatic, null, TimeSpan.FromSeconds(30));
        var sending = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), caller.Token);
        try
        {
            Assert.Equal(1, r.Link.Opened);
            caller.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.False(observed.Task.IsCompleted);
            if (failOpen) { opening.SetException(failure); }
            else { opening.SetResult(42); }
            var error = await observed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var seen = Assert.Single(error.InnerExceptions);
            // A failed open is the offline it means (#7502), carrying the open's own failure.
            if (failOpen) { Assert.Equal(failure.Message, Assert.IsType<LitePeerOfflineException>(seen).Message); }
            else { Assert.Same(failure, seen); }
            Assert.Equal(0, sends);
            Assert.Equal(failOpen ? 0 : 1, closes);
        }
        finally { opening.TrySetResult(42); }
    }

    // #7502: whatever ends the open (IO, a refused or failed handshake, a closed relay socket, no answer), nothing was sent: offline.
    [Theory]
    [InlineData("io")]
    [InlineData("refused")]
    [InlineData("crypto")]
    [InlineData("socket")]
    [InlineData("disposed")]
    [InlineData("aborted")]
    [InlineData("timeout")]
    public async Task An_open_failure_remains_offline_and_never_sends_or_closes(string why)
    {
        var sends = 0;
        var closes = 0;
        Exception open = why switch
        {
            "io" => new IOException("gone"),
            "refused" => new InvalidOperationException("gone"),
            "crypto" => new System.Security.Cryptography.CryptographicException("gone"),
            "socket" => new System.Net.WebSockets.WebSocketException("gone"),
            "disposed" => new ObjectDisposedException("gone", "gone"),
            // A relay socket abort surfaces as a cancellation the caller never asked for.
            "aborted" => new OperationCanceledException("gone"),
            _ => new TimeoutException("gone"),
        };
        var failure = await Assert.ThrowsAsync<LitePeerOfflineException>(() => RelayLiteLink.SendAfterOpenAsync(
            Task.FromException<int>(open), _ =>
            {
                sends++;
                return Task.FromResult(new LiteAck("delivered", null, "", 0));
            }, _ => { closes++; return Task.CompletedTask; }, default));
        Assert.Equal(open.Message, failure.Message);
        Assert.Equal((0, 0), (sends, closes));
    }

    // #7502 (HOME -> Chief, Dec 14): a send whose channel never opened was answered unconfirmed "channel lost" and kept as possibly
    // left, so nothing ever sent it. It is held and answered pending, and goes once the channel opens.
    [Fact]
    public async Task A_send_whose_channel_never_opened_is_held_and_resent_not_left_unconfirmed()
    {
        using var rig = new Rig();
        var custody = new Custody();
        var request = Guid.NewGuid();
        var sender = Custodial(rig, custody);
        var sends = 0;
        rig.Link.Reply = (_, ct) => RelayLiteLink.SendAfterOpenAsync(Task.FromException<int>(new InvalidOperationException("the peer is not authorized")),
            _ => { sends++; return Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0)); }, _ => Task.CompletedTask, ct);
        var held = await sender.SendAsync(Caller, Held(request), default);
        Assert.Equal((LiteKind.Pending, AgentLiteSender.HeldText, 0, true), (held.Kind, held.Code, sends, custody.IsIdle(request)));
        rig.Link.Reply = (_, _) => Task.FromResult(new LiteAck("delivered", null, request.ToString("D"), 0));
        Assert.Equal(1, await new LiteSenderResend(sender, () => [.. custody.Held.Values]).RunOnceAsync(default));
        Assert.Empty(custody.Held);
    }
}
