using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

// #5881: the host verb (agent.send) reaches a session on the person's other machine, and only theirs. Two fake hosts, each with
// its own real kill switch: a's real sender and b's real receiver, joined by the one cross-machine seam. Nothing real is reached.
public sealed class SamePersonSendTests : IDisposable
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Session = "agent_bridge_0123456789abcdef";
    static readonly byte[] AStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)], BStatic = [.. Enumerable.Range(2, 32).Select(i => (byte)i)];
    static readonly string A = Wire.DeviceId(AStatic), B = Wire.DeviceId(BStatic);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    readonly string root = Path.Combine(Path.GetTempPath(), "absameperson-" + Guid.NewGuid().ToString("N")[..8]);
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly AgentCredentials store;
    readonly AgentCredential caller;
    readonly Chan hello = new();
    readonly Deliver atB = new();

    public SamePersonSendTests()
    {
        Directory.CreateDirectory(Folder("a"));
        Directory.CreateDirectory(Folder("b"));
        store = new AgentCredentials(Folder("a"), A);
        var token = store.Mint("sess-1", "launch-1", 100, Started, AgentProtocol.ScopeRead, chain: ["agent:upstream/parent"]);
        caller = store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!;
        store.Accept(hello, caller);
    }

    public void Dispose() { key.Dispose(); try { Directory.Delete(root, true); } catch (IOException) { } }

    string Folder(string name) => Path.Combine(root, name);

    // a's view of b on the opened relay channel: by default b is a present host of this person's account with b's own key.
    static LiteChannel SeenFromA => new(B, "host", BStatic, A, Account, true);

    AgentLiteSender SenderAt(LiteChannel seen, ICrossMachineDelivery delivery)
    {
        var q = key.ExportParameters(false).Q;
        return new AgentLiteSender(new LiteKill(Folder("a")), new Relay(seen, delivery), store.IsLive,
            () => (new EcdsaEnvelopeSigner(key), [0x04, .. q.X!, .. q.Y!]), AStatic);
    }

    ToB HostB() => new(new LiteReceiver(new LiteKill(Folder("b")), atB));

    Task<object?> AgentSend(ILiteSender sender, string text = "hi") =>
        LiteAgentSend.HandleAsync(store, sender, hello, JsonSerializer.SerializeToElement(new { machine = B, session = Session, text }), windows: true,
            appendAttempt: new AgentAuditLog(Folder("a")).Append);

    [Fact]
    public async Task An_agent_send_reaches_the_session_on_the_persons_other_machine()
    {
        var b = HostB();
        var reply = Assert.IsType<LiteSendReply>(await AgentSend(SenderAt(SeenFromA, b)));
        Assert.Equal(("delivered", (string?)null), (reply.Outcome, reply.Code));
        Assert.Equal(1, b.Calls);
        Assert.Equal((B, Session, "hi"), Assert.Single(atB.Got));
    }

    // Another person's machine is not in this account's presence; an account that changed meanwhile, or a channel that is not a host,
    // is not this person either. Each is refused with its named code before anything is sent, and b types nothing.
    [Theory]
    [InlineData("notInPresence", "notSameAccount")]
    [InlineData("otherAccount", "notSameAccount")]
    [InlineData("notHost", "notSameAccount")]
    [InlineData("wrongKey", "notPeer")]
    public async Task A_send_to_a_machine_that_is_not_this_persons_is_refused_with_a_named_code_and_nothing_is_sent(string peer, string code)
    {
        var seen = peer switch
        {
            "notInPresence" => SeenFromA with { InPresence = false },
            "otherAccount" => SeenFromA with { Account = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" },
            "notHost" => SeenFromA with { PeerKind = "app" },
            _ => SeenFromA with { PeerStatic = AStatic },
        };
        var b = HostB();
        var reply = Assert.IsType<LiteSendReply>(await AgentSend(SenderAt(seen, b)));
        Assert.Equal(("refused", code), (reply.Outcome, reply.Code));
        Assert.Equal(0, b.Calls);
        Assert.Empty(atB.Got);
    }

    [Fact]
    public async Task With_the_scope_off_nothing_crosses_and_the_send_is_off()
    {
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.remote", "off"], Folder("a"), TextWriter.Null, TextWriter.Null));
        var b = HostB();
        Assert.Equal("off", Assert.IsType<LiteSendReply>(await AgentSend(SenderAt(SeenFromA, b))).Outcome);
        Assert.Equal(0, b.Calls);
    }

    // The mailbox (#5863) replaces only the delivery behind the seam: whatever it answers is the outcome, never resent.
    [Fact]
    public async Task The_delivery_seam_can_be_swapped_and_its_answer_is_the_outcome()
    {
        var swapped = new Answer(request => new LiteAck("queued", "mailbox", request, 0));
        var reply = Assert.IsType<LiteSendReply>(await AgentSend(SenderAt(SeenFromA, swapped)));
        Assert.Equal(("queued", "mailbox"), (reply.Outcome, reply.Code));
        Assert.Equal(1, swapped.Calls);
        Assert.Empty(atB.Got);
    }

    sealed class Deliver : ILiteDeliver
    {
        public List<(string Machine, string? Session, string Text)> Got { get; } = [];
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        {
            Got.Add((envelope.Body.Target.Machine, envelope.Body.Target.Session, text));
            return Task.FromResult(new LiteDelivery(true, null));
        }
    }

    // a's relay link: b is present on this account, and a send goes through the same-person seam on a's view of b.
    sealed class Relay(LiteChannel seen, ICrossMachineDelivery delivery) : ILiteLink
    {
        public string Self => A;
        public string Account => SamePersonSendTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [new PresenceEntry(B, "node-b", "host", DateTimeOffset.UnixEpoch)];
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct) =>
            SamePersonSend.SendAsync(seen, account, request, delivery, ct);
    }

    // What a sends arrives at b's receiver over b's own view of a.
    sealed class ToB(LiteReceiver b) : ICrossMachineDelivery
    {
        public int Calls;
        public Task<LiteAck> DeliverAsync(LiteChannel peer, object request, CancellationToken ct)
        {
            Calls++;
            return b.ReceiveAsync(new LiteChannel(A, "host", AStatic, B, Account, true), JsonSerializer.SerializeToElement(request), ct);
        }
    }

    // A stand-in delivery that answers for the request it was given (the signed request id rides inside the envelope).
    sealed class Answer(Func<string, LiteAck> answer) : ICrossMachineDelivery
    {
        public int Calls;
        public Task<LiteAck> DeliverAsync(LiteChannel peer, object request, CancellationToken ct)
        {
            Calls++;
            var envelope = JsonSerializer.SerializeToElement(request).GetProperty("envelope").GetString()!;
            return Task.FromResult(answer(EnvelopeRequest(envelope)));
        }
    }

    static string EnvelopeRequest(string envelope) => Envelope.Parse(AgentBridge.Roster.Codec.FromBase64Url(envelope, "envelope")).Body.Request;

    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
