using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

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
    [InlineData(false, true, true, "unconfirmed", null, false)]
    public async Task A_lookup_reports_only_what_the_receiver_did_and_sends_no_text(bool typed, bool mayHaveTyped, bool reaches, string outcome, string? code, bool loseAck = true)
    {
        using var r = new Rig(); var receiver = LostAck(r, new LiteDelivery(typed, typed ? null : "busy") { MayHaveTyped = mayHaveTyped }, reaches);
        if (!loseAck) { r.Link.Reply = (req, ct) => receiver.ReceiveAsync(new LiteChannel(Self, "host", OwnStatic, Other, Account, true), JsonSerializer.SerializeToElement(req), ct); }
        var sender = r.Sender(); var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        Assert.Equal((loseAck ? LiteKind.Unconfirmed : LiteKind.Refused, loseAck ? AgentLiteSender.TimedOut : "busy", false), (sent.Kind, sent.Code, sent.NothingSent));
        Assert.Equal(new LiteReceiptReply(outcome, code, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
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

    [Fact]
    public async Task A_request_this_credential_did_not_leave_unconfirmed_is_refused_locally_and_sent_nowhere()
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        var opened = r.Link.Opened;
        Assert.Null(await sender.ReceiptAsync(Caller, Guid.NewGuid().ToString("D"), default));
        Assert.Null(await sender.ReceiptAsync(Caller with { Id = "cred-2" }, request, default));
        Assert.Equal(opened, r.Link.Opened);
    }

    [Theory, InlineData("timeout", "lookup: " + AgentLiteSender.TimedOut), InlineData("offline", "lookup: offline")]
    [InlineData("channel", "lookup: " + AgentLiteSender.ChannelLost), InlineData("rate", "lookup: refused:rate")]
    [InlineData("lite-action", "lookup: refused:lite-action"), InlineData("weird", "lookup: " + AgentLiteSender.BadAck)]
    [InlineData("wrong-request", "lookup: " + AgentLiteSender.BadAck)]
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

    [Theory, InlineData("before", LiteReceiver.NotSameAccount), InlineData("signing", LiteReceiver.NotSameAccount)]
    [InlineData("ack", LiteReceiver.NotSameAccount), InlineData("off", "off")]
    [InlineData("send", LiteReceiver.NotSameAccount)]
    public async Task Receipt_lifetime_fences_never_resign_old_account_metadata_or_confirm_an_invalidated_ack(string when, string code)
    {
        using var r = new Rig(); LostAck(r); var change = false; var signs = 0;
        var sender = new AgentLiteSender(r.Mode, r.Link, _ => r.Live, () => { signs++; if (change) { r.Link.Account = Other; } return r.Signer; }, OwnStatic);
        if (when == "send") { var reply = r.Link.Reply; r.Link.Reply = (req, ct) => { r.Link.Account = Other; return reply(req, ct); }; }
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        var opened = r.Link.Opened; var signed = signs; var probes = 0;
        if (when == "before") { r.Link.Account = Other; } else if (when == "signing") { change = true; }
        r.Link.Reply = (_, _) => { probes++; if (when == "off") { r.Mode.On = false; } else { r.Link.Account = Other; } return Task.FromResult(new LiteAck("receipt", "delivered", sent.Request, 0) { DataSha256 = EnvelopeBody.HashOf("hello"u8) }); };
        Assert.Equal(new LiteReceiptReply("unknown", "lookup: " + code, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
        Assert.Equal(when is "ack" or "off" ? 1 : 0, probes);
        Assert.Equal((opened + probes, when is "before" or "send" ? signed : signed + 1), (r.Link.Opened, signs));
        Assert.Equal(Account, r.Link.Bound);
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

    [Theory, InlineData(false, 64), InlineData(true, 256)]
    public async Task Per_credential_and_global_limits_evict_the_oldest_lookup_but_preserve_request_ownership(bool churn, int limit)
    {
        using var r = new Rig(); r.Link.Reply = (_, _) => throw new TimeoutException();
        var (sender, request) = await Unconfirmed(r, new FakeTimeProvider());
        var requests = new List<string> { request };
        AgentCredential Credential(int i) => churn ? Caller with { Id = "cred-" + i } : Caller;
        for (var i = 1; i <= limit; i++)
        { requests.Add((await sender.SendAsync(Credential(i), new LiteSendInput(Other, "agent-b2", "hello " + i), default)).Request); }
        Assert.Null(await sender.ReceiptAsync(Caller, request, default));
        Assert.NotNull(await sender.ReceiptAsync(Credential(limit), requests[^1], default));
        Assert.NotNull(await sender.ReceiptAsync(Credential(1), requests[1], default));
        var reused = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "changed", Request: request), default);
        Assert.Equal((LiteKind.Refused, "requestReused", true), (reused.Kind, reused.Code, reused.NothingSent));
    }

    [Theory, InlineData("receipt", "refused:busy", "unknown"), InlineData("receipt", "refused", "unknown"), InlineData("receipt", "refused:", "unknown")]
    [InlineData("receipt-refused", "", "unknown"), InlineData("receipt-refused", "busy:x", "unknown"), InlineData("receipt-refused", null, "unknown")]
    [InlineData("receipt", "delivered:garbage", "unknown"), InlineData("receipt", "pending:detail", "unknown"), InlineData("receipt", "queued:detail", "unknown")]
    [InlineData("receipt", "unconfirmed:detail", "unknown"), InlineData("receipt", "in-flight:detail", "unknown"), InlineData("receipt", "delivered:", "unknown")]
    [InlineData("receipt", "delivered", "delivered"), InlineData("receipt", "pending", "pending"), InlineData("receipt", "queued", "queued")]
    [InlineData("receipt", "unconfirmed", "unconfirmed"), InlineData("receipt", "in-flight", "in-flight"), InlineData("receipt-refused", "busy", "refused")]
    [InlineData("receipt", "delivered", "unknown", null), InlineData("receipt", "delivered", "unknown", "wrong")]
    [InlineData("receipt-refused", "busy", "unknown", null), InlineData("receipt-refused", "busy", "unknown", "wrong")]
    public async Task Only_exact_canonical_receipts_with_a_matching_digest_and_plain_refusal_code_confirm_an_outcome(string status, string? code, string outcome, string? digest = "valid")
    {
        using var r = new Rig(); LostAck(r); var (sender, request) = await Unconfirmed(r);
        r.Link.Reply = (_, _) => Task.FromResult(new LiteAck(status, code, request, 0) { DataSha256 = digest == "valid" ? EnvelopeBody.HashOf("hello"u8) : digest });
        var resultCode = outcome == "refused" ? code : outcome == "unknown"
            ? "lookup: " + (status == "receipt" && code == "refused:busy" ? AgentLiteSender.UnprovenRefusal : AgentLiteSender.BadAck) : null;
        Assert.Equal(new LiteReceiptReply(outcome, resultCode, request), await sender.ReceiptAsync(Caller, request, default));
    }

    [Theory, InlineData(false, false, "agent-c3", "hello"), InlineData(false, false, "agent-b2", "changed")]
    [InlineData(true, false, "agent-c3", "hello"), InlineData(true, false, "agent-b2", "changed")]
    [InlineData(true, true, "agent-c3", "hello"), InlineData(true, true, "agent-b2", "changed")]
    public async Task Request_ownership_survives_delivery_uncertainty_and_credential_replacement(bool delivered, bool replace, string session, string text)
    {
        using var r = new Rig(); var receiver = LostAck(r); var sender = r.Sender();
        if (delivered) { r.Link.Reply = (req, ct) => receiver.ReceiveAsync(new LiteChannel(Self, "host", OwnStatic, Other, Account, true), JsonSerializer.SerializeToElement(req), ct); }
        var first = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        var opened = r.Link.Opened;
        var caller = replace ? Caller with { Id = "replacement" } : Caller; var reused = await sender.SendAsync(caller, new LiteSendInput(Other, session, text, Request: first.Request), default);
        Assert.Equal((delivered ? LiteKind.Delivered : LiteKind.Unconfirmed, LiteKind.Refused, "requestReused", true, opened), (first.Kind, reused.Kind, reused.Code, reused.NothingSent, r.Link.Opened));
        var receipt = await sender.ReceiptAsync(caller, first.Request, default);
        if (delivered) { Assert.Null(receipt); }
        else { Assert.Equal(new LiteReceiptReply("delivered", null, first.Request), receipt); }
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

}
