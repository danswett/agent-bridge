using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Codec = AgentBridge.Roster.Codec;

// #8954 sender B: the record of an unconfirmed send, the probe and what its answer maps to (agent-lite.md "Receipt lookup").
public partial class AgentLiteSenderTests
{
    // The gate is the peer's own advert in presence (#9133): open lists "receipt" on the host entry, closed lists nothing.
    static AgentLiteSender Probing(Rig r, bool open = true)
    {
        r.Link.Hosts = [new PresenceEntry(Other, "node-b", "host", DateTimeOffset.UnixEpoch, open ? PeerCaps.Host : null)];
        return new(r.Mode, r.Link, _ => r.Live, () => r.Signer, OwnStatic, null, TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(20));
    }

    // Only a host's advert opens the gate: an app entry with the same id, a host that has left, or a cap the reader does not know send nothing.
    [Theory]
    [InlineData("app", "receipt")]
    [InlineData("host", "other")]
    [InlineData(null, "receipt")]
    public async Task A_peer_that_is_not_a_present_advertising_host_gets_no_probe(string? kind, string cap)
    {
        using var r = new Rig();
        r.Link.Reply = (message, _) => Task.FromResult(new LiteAck("unconfirmed", null, RequestOf(message), 0));
        var sender = Probing(r);
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        r.Link.Hosts = kind is null ? [] : [new PresenceEntry(Other, "node-b", kind, DateTimeOffset.UnixEpoch, [cap])];
        var opened = r.Link.Opened;

        Assert.Equal(new LiteReceiptReply("unknown", AgentLiteSender.LookupUnsupported, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
        Assert.Equal(opened, r.Link.Opened);
    }

    static string RequestOf(object message)
    {
        var data = System.Text.Json.JsonSerializer.SerializeToElement(message);
        Assert.True(Codec.TryBase64Url(data.GetProperty("envelope").GetString()!, out var bytes));
        return Envelope.Parse(bytes).Body.Request;
    }

    // The first send's acknowledgement is lost after the receiver typed it; the lookup asks that receiver and carries no text.
    [Fact]
    public async Task A_lost_acknowledgement_is_answered_by_the_receivers_record_without_the_text()
    {
        using var r = new Rig();
        Receiving(r);
        var receive = r.Link.Reply;
        r.Link.Reply = async (message, ct) => { await receive(message, ct); throw new IOException("lost"); };
        var sender = Probing(r);
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        Assert.Equal(LiteKind.Unconfirmed, sent.Kind);
        r.Link.Reply = receive;

        var reply = await sender.ReceiptAsync(Caller, sent.Request, default);

        Assert.Equal(new LiteReceiptReply("delivered", null, sent.Request), reply);
        Assert.Equal("", System.Text.Json.JsonSerializer.SerializeToElement(r.Link.Request).GetProperty("text").GetString());
        Assert.Equal("hello", r.Deliver.Text);
    }

    [Theory]
    [InlineData("receipt", "queued", true, "queued", null)]
    [InlineData("receipt", "in-flight", true, "in-flight", null)]
    [InlineData("receipt-refused", "target", true, "refused", "target")]
    [InlineData("receipt", "refused:target", true, "unknown", AgentLiteSender.LookupBadAnswer)]
    [InlineData("receipt-refused", null, true, "unknown", AgentLiteSender.LookupBadAnswer)]
    [InlineData("receipt", "delivered", false, "unknown", AgentLiteSender.LookupMismatch)]
    [InlineData("unknown", null, true, "unknown", null)]
    [InlineData("refused", "lite-action", true, "unknown", AgentLiteSender.LookupRefused)]
    public async Task Only_a_matching_answer_names_a_state_and_only_receipt_refused_is_refused(string status, string? code, bool sameData, string outcome, string? expected)
    {
        using var r = new Rig();
        string? sha = null;
        r.Link.Reply = (message, _) =>
        {
            var id = RequestOf(message);
            if (sha is null)
            {
                sha = Envelope.Parse(Codec.TryBase64Url(System.Text.Json.JsonSerializer.SerializeToElement(message).GetProperty("envelope").GetString()!, out var b) ? b : []).Body.DataSha256;
                return Task.FromResult(new LiteAck("unconfirmed", null, id, 0));
            }
            return Task.FromResult(new LiteAck(status, code, id, 0) { DataSha256 = sameData ? sha : EnvelopeBody.HashOf("other"u8) });
        };
        var sender = Probing(r);
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);

        Assert.Equal(new LiteReceiptReply(outcome, expected, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
    }

    // An expects-reply receiver refusal reads unconfirmed to its caller (it may follow typing), so it keeps a record to look up;
    // the refusal itself is unchanged, and a plain send's refusal keeps none.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task An_expects_reply_receiver_refusal_keeps_a_record_and_stays_a_refusal(bool off, bool expects)
    {
        using var r = new Rig();
        var calls = 0;
        r.Link.Reply = (message, _) => Task.FromResult(++calls == 1
            ? off ? new LiteAck("refused", LiteReceiver.Off, "", 0) : new LiteAck("refused", "busy", RequestOf(message), 0)
            : new LiteAck("unknown", null, RequestOf(message), 0));
        var sender = Probing(r);
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello") { ExpectsReply = expects }, default);
        Assert.Equal((LiteKind.Refused, off ? LiteReceiver.Off : "busy", false), (sent.Kind, sent.Code, sent.NothingSent));

        var reply = await sender.ReceiptAsync(Caller, sent.Request, default);

        Assert.Equal(expects ? new LiteReceiptReply("unknown", null, sent.Request) : null, reply);
        Assert.Equal(expects ? 2 : 1, calls);
    }

    // VM5 P0 (Dec 30, 2026): an inbox-busy took nothing, so it is a vouched refusal; an older receiver answers it pending, which read queued.
    [Theory]
    [InlineData("refused")]
    [InlineData("pending")]
    public async Task A_receiver_inbox_busy_is_a_vouched_refusal_never_pending(string status)
    {
        using var r = new Rig();
        r.Link.Reply = (message, _) => Task.FromResult(new LiteAck(status, "inbox-busy: backpressure: session", RequestOf(message), 0));
        var sent = await Probing(r).SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        Assert.Equal((LiteKind.Refused, "inbox-busy: backpressure: session", true), (sent.Kind, sent.Code, sent.NothingSent));
    }

    // #9134 review: an acknowledgement without the reply marker leaves a reply send unconfirmed; a receipt carries no marker either,
    // so its record answers unsupported and asks nobody, rather than turning a matching hash into delivered.
    [Fact]
    public async Task A_reply_send_without_its_marker_is_never_proven_by_a_receipt()
    {
        using var r = new Rig();
        var calls = 0;
        string? sha = null;
        r.Link.Reply = (message, _) =>
        {
            calls++;
            var id = RequestOf(message);
            sha ??= Envelope.Parse(Codec.TryBase64Url(System.Text.Json.JsonSerializer.SerializeToElement(message).GetProperty("envelope").GetString()!, out var b) ? b : []).Body.DataSha256;
            return Task.FromResult(new LiteAck(calls == 1 ? "delivered" : "receipt", calls == 1 ? null : "delivered", id, 0) { DataSha256 = sha });
        };
        var sender = Probing(r);
        var caller = Caller with { Session = "0b8e0d4c-5a3e-4f1b-9c2d-7e6f5a4b3c2d" };
        var sent = await sender.SendAsync(caller, new LiteSendInput(Other, "agent-b2", "hello") { ReplyTo = Guid.NewGuid() }, default);
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.BadAck), (sent.Kind, sent.Code));

        Assert.Equal(new LiteReceiptReply("unknown", AgentLiteSender.LookupUnsupported, sent.Request), await sender.ReceiptAsync(caller, sent.Request, default));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData("timeout", AgentLiteSender.LookupTimeout)]
    [InlineData("off", AgentLiteSender.LookupOff)]
    [InlineData("lost", AgentLiteSender.LookupChannel)]
    public async Task Every_lookup_failure_is_unknown_with_its_reason(string how, string expected)
    {
        using var r = new Rig();
        var calls = 0;
        r.Link.Reply = async (message, ct) =>
        {
            if (++calls == 1) { return new LiteAck("unconfirmed", null, RequestOf(message), 0); }
            if (how == "lost") { throw new IOException("lost"); }
            if (how == "off") { r.Mode.On = false; }
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        };
        var sender = Probing(r);
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);

        Assert.Equal(new LiteReceiptReply("unknown", expected, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
    }

    [Fact]
    public async Task Off_unsupported_unknown_and_other_credentials_send_no_probe_and_cancellation_propagates()
    {
        using var r = new Rig();
        var calls = 0;
        r.Link.Reply = async (message, ct) =>
        {
            if (++calls == 1) { return new LiteAck("unconfirmed", null, RequestOf(message), 0); }
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        };
        var sender = Probing(r, open: false);
        var sent = await sender.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        Assert.Equal(1, r.Link.Opened);

        Assert.Equal(new LiteReceiptReply("unknown", AgentLiteSender.LookupUnsupported, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
        Assert.Null(await sender.ReceiptAsync(Caller with { Id = "cred-2" }, sent.Request, default));
        Assert.Null(await sender.ReceiptAsync(Caller, Guid.NewGuid().ToString("D"), default));
        r.Mode.On = false;
        Assert.Equal(new LiteReceiptReply("unknown", AgentLiteSender.LookupOff, sent.Request), await sender.ReceiptAsync(Caller, sent.Request, default));
        // Copilot review (#9134): with messaging off, another credential or an unknown request is still unknown, never lookup:off.
        Assert.Null(await sender.ReceiptAsync(Caller with { Id = "cred-2" }, sent.Request, default));
        Assert.Null(await sender.ReceiptAsync(Caller, Guid.NewGuid().ToString("D"), default));
        Assert.Equal(1, r.Link.Opened);

        // The same record with the gate open: the caller's own cancellation is not turned into an answer.
        r.Mode.On = true;
        var open = Probing(r);
        r.Link.Reply = (message, _) => Task.FromResult(new LiteAck("unconfirmed", null, RequestOf(message), 0));
        var again = await open.SendAsync(Caller, new LiteSendInput(Other, "agent-b2", "hello"), default);
        r.Link.Reply = async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); throw new InvalidOperationException(); };
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => open.ReceiptAsync(Caller, again.Request, cancel.Token));
    }

    [Fact]
    public void Records_keep_120_seconds_64_per_credential_and_256_in_all_evicting_the_oldest()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_000_000));
        var records = new LiteReceiptRecords(clock);
        LiteReceiptRecords.Entry Entry(string credential, int i, long at = 1_000_000) =>
            new(new LiteSender(Account, Self, "add", "s", "i", credential, "agent", "agent-bridge", "agent"), $"r{i}", Other, "agent-b2", at, "sha");

        for (var i = 0; i < 65; i++) { records.Add(Entry("c0", i)); }
        Assert.Null(records.Find("c0", "r0"));
        Assert.NotNull(records.Find("c0", "r1"));
        Assert.Null(records.Find("c1", "r1"));
        for (var c = 1; c <= 4; c++) { for (var i = 0; i < 64; i++) { records.Add(Entry($"c{c}", i)); } }
        Assert.Equal(LiteReceiptRecords.Total, records.Count);
        Assert.Null(records.Find("c0", "r64"));
        Assert.NotNull(records.Find("c4", "r63"));

        records.Add(Entry("c9", 0, at: 1_000_001));
        clock.Advance(TimeSpan.FromSeconds(LiteReceiptRecords.KeepSeconds));
        Assert.NotNull(records.Find("c9", "r0"));
        Assert.Equal(1, records.Count);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null(records.Find("c9", "r0"));
    }
}
