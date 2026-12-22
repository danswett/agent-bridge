using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class UnconfirmedSendBoundaryTests : IDisposable
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Target = "33333333333333333333333333333333";
    const string Session = "agent_bridge_0123456789abcdef";
    const string Text = "one boundary-test message";
    static readonly byte[] StaticKey = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    readonly string root = Directory.CreateTempSubdirectory("relay-boundary-").FullName;
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly Mode mode = new();
    readonly Link link = new();
    readonly Delivery delivery = new();
    readonly Channel channel = new();
    readonly AgentCredentials credentials;
    readonly AgentAuditLog audit;
    readonly string token;
    readonly ProcessAncestry ancestry;
    readonly List<string> calls = [];
    string? receiverRequest;
    AgentLiteSender? sender;
    TimeProvider? clock;
    TimeSpan ackTimeout = TimeSpan.FromSeconds(30);
    const string ReplyRequest = "8b1f0c2d-3e4a-4b5c-9d6e-7f8091a2b3c4";
    const string SenderSession = "5d0c6a43-6f1e-4d6b-9a52-3f0b8e1c2a11";
    Action? onSign;
    Func<CancellationToken, Task<LiteAck>>? probeReply;
    bool probesLost;

    public UnconfirmedSendBoundaryTests()
    {
        var started = DateTimeOffset.UtcNow;
        credentials = new AgentCredentials(root, Wire.DeviceId(StaticKey));
        audit = new AgentAuditLog(root);
        token = credentials.Mint(SenderSession, "fixture-launch", 100, started, AgentProtocol.ScopeReadReply);
        ancestry = new ProcessAncestry([new PeerProcess(100, started, "fixture-agent.exe")], true);
    }

    // A lost ack is looked up before it is reported (Eng, Dec 14): the receiver answers what that request became, and the send is
    // delivered or accepted, never resent. Switched off, nothing is asked and it stays uncertain.
    [Theory]
    [InlineData("timeout", "acknowledged", 0, "delivered")]
    [InlineData("channel-loss", "acknowledged", 0, "delivered")]
    [InlineData("mode-off", "unconfirmed", 2, "unconfirmed")]
    public async Task A_lost_ack_is_looked_up_once_and_never_resent(string failure, string outcome, int exit, string audited)
    {
        ReceiveThen(failure);
        var result = await RunAsync();

        Assert.Equal(exit, result.Exit);
        Assert.Equal(outcome, result.Reply.Outcome);
        Assert.Equal(receiverRequest, result.Reply.Request);
        if (failure == "mode-off") { Assert.Equal("mode switched off", result.Reply.Code); }
        AssertSingleDelivery(probes: failure == "mode-off" ? 0 : 1);
        AssertAudit(audited);
    }

    // The receiver restarted after it held the message durably (its replay memory is gone): its durable record says queued, but it
    // binds its body only by HMAC, so the answer carries no digest for this text (P1, #7458) and the send stays uncertain, never resent.
    [Fact]
    public async Task A_lookup_after_the_receiver_restarted_cannot_bind_its_durable_record_and_stays_uncertain()
    {
        ReceiveThen("channel-loss", restartAfter: true);
        var result = await RunAsync();

        Assert.Equal(2, result.Exit);
        Assert.Equal("unconfirmed", result.Reply.Outcome);
        Assert.Equal("channel lost", result.Reply.Code);
        AssertSingleDelivery(probes: 1);
        AssertAudit("unconfirmed");
    }

    // A receiver that does not know the request answers unknown to every bounded lookup: the send stays uncertain and is never resent.
    [Fact]
    public async Task An_unknown_answer_stays_uncertain_after_the_bounded_lookups()
    {
        ReceiveThen("channel-loss", restartAfter: true);
        delivery.Durable = false;
        var result = await RunAsync();

        Assert.Equal(2, result.Exit);
        Assert.Equal("unconfirmed", result.Reply.Outcome);
        Assert.Equal("channel lost", result.Reply.Code);
        AssertSingleDelivery(probes: 3);
    }

    [Fact]
    public async Task A_lost_pipe_reply_after_delivery_gives_an_explicit_next_step_without_sending_again()
    {
        ReceiveThen("none");
        var result = await RunAsync(losePipeReply: true);

        Assert.Equal(2, result.Exit);
        Assert.Equal("unconfirmed", result.Reply.Outcome);
        Assert.Contains("do not resend", result.Error);
        Assert.DoesNotContain("private transport detail", result.Error);
        AssertSingleDelivery();
        AssertAudit("delivered");
    }

    [Theory]
    [InlineData(false, "refused")]
    [InlineData(true, "undeliverable")]
    public async Task Known_non_delivery_is_distinct_from_a_lost_ack_and_never_tries_another_route(bool present, string outcome)
    {
        link.Present = present;
        link.Reply = (_, _) => throw new LitePeerOfflineException("offline before request");
        var result = await RunAsync();

        Assert.Equal(1, result.Exit);
        Assert.Equal("refused", result.Reply.Outcome);
        Assert.Contains("nothing was queued", result.Reply.Code);
        Assert.True(Guid.TryParseExact(result.Reply.Request, "D", out _));
        Assert.Equal(present ? 1 : 0, link.Sends);
        Assert.Empty(delivery.Received);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
        AssertAudit(outcome);
    }

    // #5315, agent-lite.md "Receipt lookup" sender B: a send left unconfirmed is looked up with a strict probe on the same link, which
    // reads the receiver's record of its first attempt and never types: delivered if it arrived, unknown if it never reached the receiver.
    [Theory]
    [InlineData("channel-loss", "delivered")]
    [InlineData("timeout", "delivered")]
    [InlineData("lost-before", "unknown")]
    public async Task An_unconfirmed_send_is_looked_up_once_and_the_probe_never_types_it_again(string failure, string outcome)
    {
        ReceiveThen(failure, probesLost: true);
        var result = await RunAsync();
        Assert.Equal("unconfirmed", result.Reply.Outcome);
        probesLost = false;

        var receipt = await ReceiptAsync(result.Reply.Request);

        Assert.Equal(new LiteReceiptReply(outcome, null, result.Reply.Request), receipt);
        Assert.Equal(outcome == "delivered" ? 1 : 0, delivery.Received.Count);
        Assert.Equal(1 + sender!.LookupTries + 1, link.Sends);
    }

    [Fact]
    public async Task A_lookup_sends_nothing_for_an_id_it_never_left_unconfirmed_and_answers_off_when_messaging_is_off()
    {
        ReceiveThen("channel-loss", probesLost: true);
        var result = await RunAsync();
        var sent = link.Sends;

        var unknown = await Assert.ThrowsAsync<ArgumentException>(() => ReceiptAsync(Guid.NewGuid().ToString("D")));
        Assert.StartsWith("refused: unknownRequest", unknown.Message);
        mode.On = false;
        Assert.Equal(new LiteReceiptReply("unknown", "lookup:off", result.Reply.Request), await ReceiptAsync(result.Reply.Request));
        Assert.Equal(sent, link.Sends);
    }

    [Fact]
    public async Task A_lookup_after_the_send_s_120_seconds_is_refused_as_unknown_and_sends_nothing()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        clock = fake;
        ReceiveThen("lost-before", probesLost: true);
        var result = await RunTickingAsync(fake);
        Assert.Equal("unconfirmed", result.Reply.Outcome);
        var sent = link.Sends;

        fake.Advance(TimeSpan.FromSeconds(121));

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => ReceiptAsync(result.Reply.Request));
        Assert.StartsWith("refused: unknownRequest", refused.Message);
        Assert.Equal(sent, link.Sends);
    }

    // Making the key can wait on its file lock: messaging switched off or a credential revoked meanwhile sends no probe.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_lookup_whose_key_outlasts_the_mode_or_the_credential_sends_no_probe(bool modeOff)
    {
        ReceiveThen("channel-loss", probesLost: true);
        var result = await RunAsync();
        var sent = link.Sends;
        onSign = () => { if (modeOff) { mode.On = false; } else { credentials.Revoke(SenderSession, "test"); } };

        var reply = await sender!.ReceiptAsync(credentials.Check(token, ancestry).Accepted!, result.Reply.Request, default);

        Assert.Equal(modeOff ? "lookup:off" : "lookup:" + AgentLiteSender.NoCredential, reply!.Code);
        Assert.Equal(sent, link.Sends);
    }

    // #9042 review: a signer factory that throws while it loads the key is a lookup failure (no signer), never an escaping exception.
    [Fact]
    public async Task A_lookup_whose_key_cannot_be_loaded_is_unknown_without_a_signer_and_sends_no_probe()
    {
        ReceiveThen("channel-loss", probesLost: true);
        var result = await RunAsync();
        var sent = link.Sends;
        onSign = () => throw new IOException("key file locked");

        var reply = await sender!.ReceiptAsync(credentials.Check(token, ancestry).Accepted!, result.Reply.Request, default);

        Assert.Equal(new LiteReceiptReply("unknown", "lookup:" + AgentLiteSender.NoSigner, result.Reply.Request), reply);
        Assert.Equal(sent, link.Sends);
    }

    // Messaging switched off cancels the probe; switched on again before the probe unwinds, it is still off, never a timeout.
    [Fact]
    public async Task A_lookup_cancelled_by_messaging_off_stays_off_when_messaging_comes_back()
    {
        ReceiveThen("channel-loss", probesLost: true);
        var result = await RunAsync();
        probesLost = false;
        probeReply = async ct =>
        {
            mode.On = false;
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { mode.On = true; }
            throw new InvalidOperationException();
        };

        Assert.Equal(new LiteReceiptReply("unknown", "lookup:off", result.Reply.Request), await ReceiptAsync(result.Reply.Request));
    }

    // The record lives 120 s from the send: at exactly 120 s it is gone.
    [Fact]
    public async Task A_lookup_at_exactly_the_send_s_120_seconds_is_refused_as_unknown()
    {
        var fake = new FakeTimeProvider(DateTimeOffset.UtcNow);
        clock = fake;
        var start = fake.GetUtcNow();
        ReceiveThen("lost-before", probesLost: true);
        var result = await RunTickingAsync(fake);
        var sent = link.Sends;

        fake.Advance(start + TimeSpan.FromSeconds(120) - fake.GetUtcNow());

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => ReceiptAsync(result.Reply.Request));
        Assert.StartsWith("refused: unknownRequest", refused.Message);
        Assert.Equal(sent, link.Sends);
    }
    // A reply's send is confirmed only by an acknowledgement echoing its reply marker; a receipt proves only the text, so it keeps no record.
    [Fact]
    public async Task An_unconfirmed_reply_keeps_no_record_for_a_lookup()
    {
        ReceiveThen("channel-loss", probesLost: true);
        var result = await RunAsync(replyTo: Guid.NewGuid().ToString("D"));
        Assert.Equal("unconfirmed", result.Reply.Outcome);
        var sent = link.Sends;
        probesLost = false;

        var refused = await Assert.ThrowsAsync<ArgumentException>(() => ReceiptAsync(result.Reply.Request));
        Assert.StartsWith("refused: unknownRequest", refused.Message);
        Assert.Equal(sent, link.Sends);
    }
    // The send's own lookups wait LookupGap on the fake clock between probes: tick it until the send returns.
    async Task<(int Exit, LiteSendReply Reply, string Error)> RunTickingAsync(FakeTimeProvider fake)
    {
        var run = RunAsync();
        while (!run.IsCompleted) { fake.Advance(TimeSpan.FromMilliseconds(10)); await Task.Delay(1); }
        return await run;
    }

    async Task<LiteReceiptReply> ReceiptAsync(string request) =>
        Assert.IsType<LiteReceiptReply>(await LiteAgentReceipt.HandleAsync(credentials, (object?)sender as ILiteReceipts, channel,
            JsonSerializer.SerializeToElement(new { request }), windows: true, appendAttempt: audit.Append));

    void ReceiveThen(string failure, bool restartAfter = false, bool probesLost = false)
    {
        this.probesLost = probesLost;
        if (failure == "timeout") { ackTimeout = TimeSpan.FromMilliseconds(200); }
        var receiver = new LiteReceiver(new Mode(), delivery);
        link.Reply = async (request, ct) =>
        {
            var channel = new LiteChannel(link.Self, "host", StaticKey, Target, Account, true);
            // A probe carries no text; after a restart a fresh receiver (no replay memory) answers it. A lost probe never arrives.
            if (JsonSerializer.SerializeToElement(request).GetProperty("text").GetString() == "")
            {
                link.Probes++;
                if (this.probesLost) { throw new IOException("probe lost"); }
                if (probeReply is { } replace) { return await replace(ct); }
                return await (restartAfter ? new LiteReceiver(new Mode(), delivery) : receiver).ReceiveAsync(channel, JsonSerializer.SerializeToElement(request), ct);
            }
            if (failure == "lost-before") { throw new IOException("private transport detail"); }
            var ack = await receiver.ReceiveAsync(channel, JsonSerializer.SerializeToElement(request), ct);
            Assert.Equal("delivered", ack.Status);
            receiverRequest = ack.Request;
            if (failure == "channel-loss") { throw new IOException("private transport detail"); }
            if (failure is "timeout" or "mode-off")
            {
                if (failure == "mode-off") { mode.On = false; }
                await Task.Delay(Timeout.Infinite, ct);
            }
            return ack;
        };
    }

    async Task<(int Exit, LiteSendReply Reply, string Error)> RunAsync(bool losePipeReply = false, string? replyTo = null)
    {
        var point = key.ExportParameters(false).Q;
        sender = new AgentLiteSender(mode, link, credentials.IsLive,
            () => { onSign?.Invoke(); return (new EcdsaEnvelopeSigner(key), [0x04, .. point.X!, .. point.Y!]); }, StaticKey,
            time: clock, ackTimeout: ackTimeout, watchEvery: TimeSpan.FromMilliseconds(1)) { LookupGap = TimeSpan.FromMilliseconds(10) };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var exit = await SendCommands.RunAsync(
            ["send", "--machine", Target, "--session", Session, "--text", Text, .. replyTo is null ? Array.Empty<string>() : ["--reply-to", replyTo, "--request-id", ReplyRequest]], root, output, error, token, async (op, data) =>
            {
                calls.Add(op);
                switch (op)
                {
                    case Ops.Hello: return JsonSerializer.SerializeToElement(new { });
                    case AgentProtocol.Hello:
                        var hello = Assert.IsType<AgentHelloRequest>(data);
                        var credential = credentials.Check(hello.Token, ancestry).Accepted;
                        Assert.NotNull(credential);
                        credentials.Accept(channel, credential);
                        return JsonSerializer.SerializeToElement(new { });
                    case LiteAgentSend.Op:
                        var reply = await LiteAgentSend.HandleAsync(credentials, sender, channel,
                            JsonSerializer.SerializeToElement(data, ProtocolJson.Options), windows: true, appendAttempt: audit.Append);
                        if (losePipeReply) { throw new IOException("private transport detail"); }
                        return JsonSerializer.SerializeToElement(reply, ProtocolJson.Options);
                    default: throw new Xunit.Sdk.XunitException($"unexpected route: {op}");
                }
            }).WaitAsync(TimeSpan.FromSeconds(10));
        var line = Assert.Single(output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries));
        return (exit, JsonSerializer.Deserialize<LiteSendReply>(line, ProtocolJson.Options)!, error.ToString());
    }

    void AssertSingleDelivery(int probes = 0)
    {
        var received = Assert.Single(delivery.Received);
        Assert.Equal(Text, received.Text);
        Assert.Equal(Session, received.Envelope.Body.Target.Session);
        Assert.Equal(receiverRequest, received.Envelope.Body.Request);
        Assert.Equal(1 + probes, link.Sends);
        Assert.Equal(probes, link.Probes);
        Assert.Equal(new[] { Ops.Hello, AgentProtocol.Hello, LiteAgentSend.Op }, calls);
    }

    void AssertAudit(string outcome)
    {
        var rows = Directory.GetFiles(Path.Combine(root, AgentAuditLog.FolderName), "agents-*.jsonl")
            .SelectMany(File.ReadAllLines).Select(line => JsonSerializer.Deserialize<JsonElement>(line))
            .Where(row => row.TryGetProperty("action", out _)).ToArray();
        Assert.Equal(new[] { "attempted", outcome }, rows.Select(row => row.GetProperty("outcome").GetString()));
    }

    public void Dispose() { key.Dispose(); Directory.Delete(root, true); }

    sealed class Mode : ILiteMode
    {
        volatile bool on = true;
        public bool On { get => on; set => on = value; }
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) => On = false;
    }

    sealed class Link : ILiteLink
    {
        public bool Present = true;
        public int Sends, Probes;
        public Func<object, CancellationToken, Task<LiteAck>> Reply = (_, _) => throw new InvalidOperationException();
        public string Self => Wire.DeviceId(StaticKey);
        public string Account => UnconfirmedSendBoundaryTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => Present ? [new(Target, "fixture", "host", DateTimeOffset.UtcNow)] : [];
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
        {
            Assert.Equal(Target, peerId);
            Assert.Equal(Account, account);
            Sends++;
            return Reply(request, ct);
        }
    }

    // The receiver's durable record (the lane's journal or mailbox row in production): what a request it holds became.
    sealed class Delivery : ILiteDeliver, ILiteReceiptRecord
    {
        public readonly List<(VerifiedEnvelope Envelope, string Text)> Received = [];
        public bool Durable = true;
        public LiteDelivery? Recorded(VerifiedEnvelope envelope) => Durable && Received.Any(r => r.Envelope.Body.Request == envelope.Body.Request)
            ? new LiteDelivery(false, null) { Outcome = LiteKind.Queued, Durable = true } : null;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        {
            Received.Add((envelope, text));
            return Task.FromResult(new LiteDelivery(true, null));
        }
    }

    sealed class Channel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
