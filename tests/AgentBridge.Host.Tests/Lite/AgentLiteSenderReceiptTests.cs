using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #3875 slice 2: the sender keeps a small record of each unconfirmed send and asks the target host what its first attempt became.
public partial class AgentLiteSenderTests
{
    // The receiver answers like the real one, but the first acknowledgement is lost on the way back (the send ends unconfirmed).
    static LiteReceiver LostAck(Rig r, LiteDelivery? result = null, bool reaches = true)
    {
        r.Deliver = new Deliver(result ?? new LiteDelivery(true, null));
        var receiver = new LiteReceiver(new Mode(), r.Deliver);
        var channel = new LiteChannel(Self, "host", OwnStatic, Other, Account, true);
        var calls = 0;
        r.Link.Reply = async (req, ct) =>
        {
            if (++calls == 1)
            { if (reaches) { await receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(req), ct); } throw new TimeoutException(); }
            return await receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(req), ct);
        };
        return receiver;
    }

    static async Task<(AgentLiteSender Sender, string Request)> Unconfirmed(Rig r, TimeProvider? time = null)
    {
        var sender = r.Sender(time);
        var outcome = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        Assert.Equal(LiteKind.Unconfirmed, outcome.Kind);
        return (sender, outcome.Request);
    }

    [Theory, InlineData(true, false, true, "delivered", null), InlineData(false, false, true, "refused", "busy")]
    [InlineData(false, true, true, "unconfirmed", null), InlineData(true, false, false, "unknown", null)]
    public async Task A_lookup_reports_only_what_the_receiver_did_and_sends_no_text(bool typed, bool mayHaveTyped, bool reaches, string outcome, string? code)
    {
        using var r = new Rig(); LostAck(r, new LiteDelivery(typed, typed ? null : "busy") { MayHaveTyped = mayHaveTyped }, reaches);
        var (sender, request) = await Unconfirmed(r);
        Assert.Equal(new LiteReceiptReply(outcome, code, request), await sender.ReceiptAsync(Caller, request, default));
        var asked = JsonSerializer.SerializeToElement(r.Link.Request!);
        Assert.Equal("", asked.GetProperty("text").GetString());
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Recreating_only_the_sender_cannot_confirm_different_text_from_the_surviving_receivers_journal(bool script)
    {
        using var r = new Rig(); Receiving(r);
        var caller = script ? AgentCredential.Script("cred-script", Self, "fixture", DateTimeOffset.UtcNow) : Caller;
        var first = await r.Sender().SendAsync(caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        var restarted = r.Sender();
        var reused = await restarted.SendAsync(caller, new LiteSendInput(Other, "agent-b2", "changed", Request: first.Request), default);
        Assert.Equal((LiteKind.Delivered, LiteKind.Refused, LiteReceiver.Replay), (first.Kind, reused.Kind, reused.Code));
        Assert.Equal(new LiteReceiptReply("unknown", "lookup: " + AgentLiteSender.BadAck, first.Request), await restarted.ReceiptAsync(caller, first.Request, default));
        Assert.Equal("hello", r.Deliver.Text);
    }

    [Theory, InlineData("receipt", "delivered", null), InlineData("receipt", "delivered", "wrong")]
    [InlineData("receipt-refused", "busy", null), InlineData("receipt-refused", "busy", "wrong")]
    public async Task A_receipt_without_the_original_payload_digest_never_confirms_an_outcome(string status, string code, string? digest)
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        r.Link.Reply = (_, _) => Task.FromResult(JsonSerializer.SerializeToElement(new { status, code, request, killEpoch = 0, dataSha256 = digest }).Deserialize<LiteAck>()!);
        Assert.Equal(new LiteReceiptReply("unknown", "lookup: " + AgentLiteSender.BadAck, request), await sender.ReceiptAsync(Caller, request, default));
    }

    // The pipe reports an expects-reply receiver refusal as unconfirmed under its request id, so the sender keeps it for a lookup.
    [Fact]
    public async Task A_receiver_refusal_that_arrived_can_still_be_looked_up()
    {
        using var r = new Rig(); var receiver = LostAck(r, new LiteDelivery(false, "busy") { MayHaveTyped = true });
        r.Link.Reply = (req, ct) => receiver.ReceiveAsync(new LiteChannel(Self, "host", OwnStatic, Other, Account, true), JsonSerializer.SerializeToElement(req), ct);
        var sender = r.Sender(); var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        Assert.Equal((LiteKind.Refused, "busy", false), (sent.Kind, sent.Code, sent.NothingSent));
        Assert.Equal(new LiteReceiptReply("unconfirmed", null, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
    }

    [Fact]
    public async Task A_request_this_credential_did_not_leave_unconfirmed_is_refused_locally_and_sent_nowhere()
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        var opened = r.Link.Opened;
        Assert.Null(await sender.ReceiptAsync(Caller, Guid.NewGuid().ToString("D"), default));
        Assert.Null(await sender.ReceiptAsync(Caller with { Id = "cred-2" }, request, default));
        Assert.Equal(opened, r.Link.Opened);
    }

    public static IEnumerable<object[]> LookupFailures() =>
    [
        ["timeout", "lookup: " + AgentLiteSender.TimedOut],
        ["offline", "lookup: offline"],
        ["channel", "lookup: " + AgentLiteSender.ChannelLost],
        ["rate", "lookup: refused:rate"],
        ["lite-action", "lookup: refused:lite-action"],
        ["weird", "lookup: " + AgentLiteSender.BadAck],
        ["wrong-request", "lookup: " + AgentLiteSender.BadAck],
    ];

    [Theory, MemberData(nameof(LookupFailures))]
    public async Task Anything_that_goes_wrong_with_the_lookup_itself_is_unknown_never_refused_so_the_send_stays_uncertain(string failure, string code)
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        r.Link.Reply = (_, _) => failure switch
        {
            "timeout" => throw new TimeoutException(),
            "offline" => throw new LitePeerOfflineException("gone"),
            "channel" => throw new InvalidOperationException(),
            "rate" => Task.FromResult(new LiteAck("refused", "rate", request, 0)),
            "lite-action" => Task.FromResult(new LiteAck("refused", "lite-action", request, 0)),
            "weird" => Task.FromResult(new LiteAck("weird", null, request, 0)),
            _ => Task.FromResult(new LiteAck("receipt", "delivered", Guid.NewGuid().ToString("D"), 0)),
        };
        Assert.Equal(new LiteReceiptReply("unknown", code, request), await sender.ReceiptAsync(Caller, request, default));
    }

    [Fact]
    public async Task A_lookup_with_messaging_off_or_a_lapsed_credential_is_unknown_and_sends_nothing()
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        var opened = r.Link.Opened;
        r.Mode.On = false;
        Assert.Equal("unknown", (await sender.ReceiptAsync(Caller, request, default))!.Outcome);
        r.Mode.On = true; r.Live = false;
        Assert.Equal("unknown", (await sender.ReceiptAsync(Caller, request, default))!.Outcome);
        Assert.Equal(opened, r.Link.Opened);
    }

    [Theory, InlineData("off"), InlineData("caller"), InlineData("timeout")]
    public async Task Cancelling_a_lookup_during_channel_open_closes_the_late_channel_without_sending_a_probe(string reason)
    {
        using var r = new Rig(); LostAck(r);
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => r.Live, () => r.Signer, OwnStatic, null,
            reason == "timeout" ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(1));
        var request = (await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default)).Request;
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opening = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (probes, closes) = (0, 0);
        r.Link.Reply = (_, ct) =>
        {
            entered.SetResult();
            return RelayLiteLink.SendAfterOpenAsync(opening.Task,
                _ => { probes++; return Task.FromResult(new LiteAck("receipt", "delivered", request, 0)); },
                _ => { closes++; closed.SetResult(); return Task.CompletedTask; }, ct);
        };
        var lookup = sender.ReceiptAsync(Caller, request, caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reason == "off") { r.Mode.On = false; }
            if (reason == "caller") { caller.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => lookup.WaitAsync(TimeSpan.FromSeconds(5))); }
            else { Assert.Equal(new LiteReceiptReply("unknown", "lookup: " + (reason == "off" ? "off" : AgentLiteSender.TimedOut), request), await lookup.WaitAsync(TimeSpan.FromSeconds(5))); }
            Assert.False(opening.Task.IsCompleted);
            Assert.Equal((0, 0), (probes, closes));
        }
        finally
        {
            caller.Cancel();
            opening.TrySetResult(42);
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal((0, 1), (probes, closes));
    }

    [Fact]
    public async Task A_lookup_times_out_on_the_senders_clock_and_never_on_the_wall_clock()
    {
        using var r = new Rig(); LostAck(r);
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        var (sender, request) = await Unconfirmed(r, time);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        r.Link.Reply = async (_, ct) =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new LiteAck("receipt", "delivered", request, 0);
        };
        var lookup = sender.ReceiptAsync(Caller, request, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The rig's 200 ms limit has long passed on the wall clock, but not on the sender's paused clock.
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.False(lookup.IsCompleted);
        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(new LiteReceiptReply("unknown", "lookup: " + AgentLiteSender.TimedOut, request), await lookup.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task A_lookup_acknowledgement_after_messaging_turns_off_does_not_confirm_delivery()
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        r.Link.Reply = (_, _) => { r.Mode.On = false; return Task.FromResult(new LiteAck("receipt", "delivered", request, 0)); };
        Assert.Equal(new LiteReceiptReply("unknown", "lookup: off", request), await sender.ReceiptAsync(Caller, request, default));
    }

    [Theory, InlineData(10), InlineData(121)]
    public async Task The_request_record_lasts_as_long_as_the_original_envelope_and_no_longer(int wait)
    {
        using var r = new Rig();
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000).AddMilliseconds(500));
        r.Link.Reply = (_, _) => { time.Advance(TimeSpan.FromSeconds(wait)); throw new TimeoutException(); };
        var (sender, request) = await Unconfirmed(r, time);
        r.Link.Reply = (_, _) => Task.FromResult(new LiteAck("unknown", null, request, 0));
        if (wait < 120)
        {
            time.Advance(TimeSpan.FromSeconds(119 - wait));
            Assert.NotNull(await sender.ReceiptAsync(Caller, request, default));
            time.Advance(TimeSpan.FromMilliseconds(500));
        }
        Assert.Null(await sender.ReceiptAsync(Caller, request, default));
        var opened = r.Link.Opened;
        var reused = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "changed", Request: request), default);
        Assert.Equal((LiteKind.Refused, "requestReused", true, opened), (reused.Kind, reused.Code, reused.NothingSent, r.Link.Opened));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Expired_records_from_other_credentials_are_removed_on_lookups_and_sends(bool remember)
    {
        using var r = new Rig(); var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
        r.Link.Reply = (_, _) => throw new TimeoutException();
        var (sender, request) = await Unconfirmed(r, time);
        time.Advance(TimeSpan.FromSeconds(120));
        var caller = Caller with { Id = "fresh" };
        if (remember) { await sender.SendAsync(caller, new LiteSendInput(Other, "agent-b2", "hello"), default); }
        else { Assert.Null(await sender.ReceiptAsync(caller, request, default)); }
        var records = (System.Collections.ICollection)typeof(AgentLiteSender).GetField("records", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(sender)!;
        Assert.Equal(remember ? 1 : 0, records.Count);
    }

    [Fact]
    public async Task Credential_churn_is_globally_bounded_and_evicts_the_oldest_record()
    {
        using var r = new Rig(); r.Link.Reply = (_, _) => throw new TimeoutException();
        var (sender, request) = await Unconfirmed(r, new FakeTimeProvider());
        LiteOutcome last = null!;
        for (var i = 1; i <= 256; i++)
        { last = await sender.SendAsync(Caller with { Id = "cred-" + i }, new LiteSendInput(Other, "agent-b2", "hello"), default); }
        Assert.Null(await sender.ReceiptAsync(Caller, request, default));
        Assert.NotNull(await sender.ReceiptAsync(Caller with { Id = "cred-256" }, last.Request, default));
        var reused = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "changed", Request: request), default);
        Assert.Equal((LiteKind.Refused, "requestReused", true), (reused.Kind, reused.Code, reused.NothingSent));
    }

    [Theory, InlineData("receipt", "refused:busy", "unknown"), InlineData("receipt", "refused", "unknown"), InlineData("receipt", "refused:", "unknown")]
    [InlineData("receipt-refused", "", "unknown"), InlineData("receipt-refused", "busy:x", "unknown"), InlineData("receipt-refused", null, "unknown")]
    [InlineData("receipt", "delivered:garbage", "unknown"), InlineData("receipt", "pending:detail", "unknown"), InlineData("receipt", "queued:detail", "unknown")]
    [InlineData("receipt", "unconfirmed:detail", "unknown"), InlineData("receipt", "in-flight:detail", "unknown"), InlineData("receipt", "delivered:", "unknown")]
    [InlineData("receipt", "delivered", "delivered"), InlineData("receipt", "pending", "pending"), InlineData("receipt", "queued", "queued")]
    [InlineData("receipt", "unconfirmed", "unconfirmed"), InlineData("receipt", "in-flight", "in-flight"), InlineData("receipt-refused", "busy", "refused")]
    public async Task Only_exact_canonical_receipts_with_a_plain_refusal_code_confirm_an_outcome(string status, string? code, string outcome)
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        r.Link.Reply = (_, _) => Task.FromResult(new LiteAck(status, code, request, 0) { DataSha256 = EnvelopeBody.HashOf("hello"u8) });
        var resultCode = outcome == "refused" ? code : outcome == "unknown"
            ? "lookup: " + (status == "receipt" && code == "refused:busy" ? AgentLiteSender.UnprovenRefusal : AgentLiteSender.BadAck) : null;
        Assert.Equal(new LiteReceiptReply(outcome, resultCode, request), await sender.ReceiptAsync(Caller, request, default));
    }

    [Fact]
    public async Task A_request_id_reused_for_another_target_is_refused_before_dispatch()
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r); var opened = r.Link.Opened;
        var reused = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-c3", "hello", Request: request), default);
        Assert.Equal((LiteKind.Refused, "requestReused", true, opened), (reused.Kind, reused.Code, reused.NothingSent, r.Link.Opened));
        Assert.Equal(new LiteReceiptReply("delivered", null, request), await sender.ReceiptAsync(Caller, request, default));
    }

    [Theory, InlineData(false, "agent-c3", "hello"), InlineData(false, "agent-b2", "changed")]
    [InlineData(true, "agent-c3", "hello"), InlineData(true, "agent-b2", "changed")]
    public async Task A_delivered_request_id_reused_for_another_target_or_text_is_refused_even_after_credential_replacement(bool replace, string session, string text)
    {
        using var r = new Rig(); var receiver = LostAck(r); var sender = r.Sender();
        r.Link.Reply = (req, ct) => receiver.ReceiveAsync(new LiteChannel(Self, "host", OwnStatic, Other, Account, true), JsonSerializer.SerializeToElement(req), ct);
        var first = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        r.Link.Reply = (_, _) => Task.FromResult(new LiteAck("receipt", "delivered", first.Request, 0)); var opened = r.Link.Opened;
        var caller = replace ? Caller with { Id = "replacement" } : Caller; var reused = await sender.SendAsync(caller, new LiteSendInput(Other, session, text, Request: first.Request), default);
        Assert.Equal((LiteKind.Delivered, LiteKind.Refused, "requestReused", true, opened), (first.Kind, reused.Kind, reused.Code, reused.NothingSent, r.Link.Opened));
        Assert.Null(await sender.ReceiptAsync(caller, first.Request, default));
    }

    [Theory, InlineData("agent-c3", "hello"), InlineData("agent-b2", "changed")]
    public async Task Racing_sends_of_one_request_id_to_different_targets_or_texts_are_refused_before_dispatch(string session, string text)
    {
        using var r = new Rig(); var calls = 0;
        var (first, sender, request) = (new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), r.Sender(), Guid.NewGuid().ToString("D"));
        r.Link.Reply = async (_, _) => { if (++calls == 1) { await first.Task; return new LiteAck("delivered", null, request, 0); } throw new TimeoutException(); };
        var a = sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello", Request: request), default);
        var b = await sender.SendAsync(Caller, new LiteSendInput(Other, session, text, Request: request), default);
        try { Assert.Equal((LiteKind.Refused, "requestReused", true, 1), (b.Kind, b.Code, b.NothingSent, calls)); Assert.Null(await sender.ReceiptAsync(Caller, request, default)); }
        finally { first.TrySetResult(); }
        Assert.Equal(LiteKind.Delivered, (await a).Kind);
    }

    [Fact]
    public async Task One_credential_keeps_at_most_sixty_four_records_and_the_oldest_goes_first()
    {
        using var r = new Rig(); r.Link.Reply = (_, _) => throw new TimeoutException();
        var sender = r.Sender();
        var requests = new List<string>();
        for (var i = 0; i < AgentLiteSender.MaxReceiptRecords + 1; i++)
        { requests.Add((await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello " + i), default)).Request); }
        Assert.Null(await sender.ReceiptAsync(Caller, requests[0], default));
        Assert.NotNull(await sender.ReceiptAsync(Caller, requests[^1], default));
        Assert.NotNull(await sender.ReceiptAsync(Caller, requests[1], default));
        var reused = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "changed", Request: requests[0]), default);
        Assert.Equal((LiteKind.Refused, "requestReused", true), (reused.Kind, reused.Code, reused.NothingSent));
    }
}
