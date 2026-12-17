using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8018 (S1): a receipt asked after the receiver's 150 s replay memory, or after its restart, used to answer lookup:unproven for every
// text, since the durable record lent no digest. The record now keeps a keyed digest of the signed one, and a probe names the digest
// it asks about. Run on both of the lane's records: the typed journal record and the mailbox row.
public sealed partial class AgentLiteDeliveryTests
{
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_late_receipt_after_a_receiver_restart_tells_the_outcome_for_the_text_that_send_sealed(bool mailbox)
    {
        using var late = await LateAsk.HeldAsync(mailbox);
        late.Restart();
        Assert.Equal((late.Became, null), await late.AskAsync(late.Sender));
        Assert.Equal(Digest("hi"), late.Probes[^1].GetProperty("dataSha256").GetString());
        Assert.Equal(("receipt", late.Became, Digest("hi")), (late.Answers[^1].Status, late.Answers[^1].Code, late.Answers[^1].DataSha256));
    }

    // The reused id with edited text (#7458 P1), now that a durable record can prove a body: it proves only the one it was made for.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_late_receipt_for_other_text_under_the_reused_id_stays_unproven_and_is_lent_no_digest(bool mailbox)
    {
        using var late = await LateAsk.HeldAsync(mailbox);
        late.Restart();
        var edited = late.NewSender();
        var reused = await edited.SendAsync(LateAsk.Caller, new LiteSendInput(LateAsk.Machine, Target, "other text", Request: Req) { ExpectsReply = true }, default);
        Assert.Equal((LiteKind.Refused, "requestReused"), (reused.Kind, reused.Code));
        Assert.Equal(("unknown", $"lookup:unproven:{late.Became}"), await late.AskAsync(edited));
        Assert.Equal(Digest("other text"), late.Probes[^1].GetProperty("dataSha256").GetString());
        Assert.Equal(("receipt", late.Became, null), (late.Answers[^1].Status, late.Answers[^1].Code, late.Answers[^1].DataSha256));
        // The refused reuse left its own digest in the replay memory; the first text is still proved from the record.
        Assert.Equal((late.Became, null), await late.AskAsync(late.Sender));
        // And a probe that names none is not lent the digest that memory holds for the refused reuse.
        late.OlderSender = true;
        Assert.Equal(("unknown", $"lookup:unproven:{late.Became}"), await late.AskAsync(edited));
    }

    // An older sender's probe names no digest: answered as before this change, the state and no digest.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_probe_that_names_no_digest_is_answered_with_the_state_and_no_digest(bool mailbox)
    {
        using var late = await LateAsk.HeldAsync(mailbox);
        late.Restart();
        late.OlderSender = true;
        Assert.Equal(("unknown", $"lookup:unproven:{late.Became}"), await late.AskAsync(late.Sender));
        Assert.False(late.Probes[^1].TryGetProperty("dataSha256", out _));
        Assert.Equal(("receipt", late.Became, null), (late.Answers[^1].Status, late.Answers[^1].Code, late.Answers[^1].DataSha256));
    }

    // A record written before this change has no keyed digest. Nothing is migrated: it reads as it always did and proves nothing.
    [Theory, InlineData(false), InlineData(true)]
    public async Task A_record_written_without_a_keyed_digest_still_answers_and_proves_nothing(bool mailbox)
    {
        using var late = await LateAsk.HeldAsync(mailbox);
        late.Restart(withoutKeyedDigest: true);
        Assert.Equal(("unknown", $"lookup:unproven:{late.Became}"), await late.AskAsync(late.Sender));
        Assert.Equal(("receipt", late.Became, null), (late.Answers[^1].Status, late.Answers[^1].Code, late.Answers[^1].DataSha256));
    }

    // Engineering's ruling: keyed and domain-separated, never a plain hash. A short message's digest can be guessed, so nothing in the
    // record may confirm a guess without the journal key; and the label keeps this use of the key apart from every other.
    [Theory, InlineData(false), InlineData(true)]
    public async Task The_durable_record_keeps_only_a_keyed_domain_separated_digest(bool mailbox)
    {
        using var late = await LateAsk.HeldAsync(mailbox);
        var sha = SHA256.HashData("hi"u8);
        var file = string.Join("\n", late.Rig.Disk.Select(Encoding.UTF8.GetString));
        Assert.All(new[] { Digest("hi"), Convert.ToBase64String(sha), Convert.ToHexString(sha) }, plain => Assert.DoesNotContain(plain, file, StringComparison.OrdinalIgnoreCase));
        var first = JsonNode.Parse(late.Rig.Disk.First(bytes => Encoding.UTF8.GetString(bytes).Contains(Req)))!;
        // The rig's journal key is 32 zero bytes.
        using var keyed = new HMACSHA256(new byte[32]);
        Assert.Equal(Convert.ToBase64String(keyed.ComputeHash(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[] { "lite-receipt-digest-v1", Target, Req, Digest("hi") })))),
            (string?)first["receiptDigest"]);
        Assert.Single(late.Rig.Disk, bytes => Encoding.UTF8.GetString(bytes).Contains("receiptDigest"));
    }

    // An offer refused before any record (here an empty body) leaves nothing behind for a later offer that reuses its id with another body.
    [Fact]
    public void A_refused_offers_digest_never_reaches_a_later_offer_that_reuses_its_id()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var r = new LaneRig(f);
        var sender = new DeliverySender("peer/sess-9");
        Assert.Equal("emptyReply", r.Lane.Offer(Guid.Parse(Req), Target, sender, " ", () => true, dataSha256: Digest("first")).Code);
        Assert.Equal(DeliveryOfferState.Pending, r.Lane.Offer(Guid.Parse(Req), Target, sender, "second", () => true).State);
        Assert.DoesNotContain(r.Disk, bytes => Encoding.UTF8.GetString(bytes).Contains("receiptDigest"));
        Assert.False(r.Lane.ReceiptProves(Guid.Parse(Req), Target, Digest("first")));
    }

    // The host offers through its lane composition, not a bare scheduler: the signed digest has to survive that hop too.
    [Fact]
    public async Task The_lane_composition_carries_the_signed_digest_to_the_journal_record()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        Assert.Equal(LiteKind.Pending, (await f.Build(composition: lane).DeliverAsync(Envelope("hi"), "hi", default)).Outcome);
        Assert.True(lane.Resolve().Scheduler!.ReceiptProves(Guid.Parse(Req), Target, Digest("hi")));
        Assert.False(lane.Resolve().Scheduler!.ReceiptProves(Guid.Parse(Req), Target, Digest("other text")));
    }

    static string Digest(string text) => EnvelopeBody.HashOf(Encoding.UTF8.GetBytes(text));

    // A sending host's real AgentLiteSender wired straight to this host's receiver, lane and journal. The send is taken (typed and
    // delivered, or filed in the mailbox and queued); then the replay memory lapses, and Restart puts a new receiver, lane and journal
    // over the same records.
    sealed class LateAsk : ILiteLink, IDisposable
    {
        public const string Machine = "22222222222222222222222222222222";
        public static readonly AgentCredential Caller = new("cred-1", "sess-9", "launch", 1, DateTimeOffset.UnixEpoch, "s", 0, [], DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue);
        static readonly byte[] Static = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
        readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        readonly Fixture f = new() { Account = new string('a', 32) };
        readonly string folder = Path.Combine(Path.GetTempPath(), "ab-late-receipt-" + Guid.NewGuid().ToString("N"));
        readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
        readonly bool mailbox;
        LiteReceiver receiver;
        public LaneRig Rig;
        public readonly AgentLiteSender Sender;
        public readonly List<JsonElement> Probes = [];
        public readonly List<LiteAck> Answers = [];
        public bool OlderSender;
        public string Became => mailbox ? "queued" : "delivered";

        LateAsk(bool mailbox)
        {
            this.mailbox = mailbox;
            f.Launch(LaunchProtocol.Ask);
            Rig = Open(null);
            receiver = new(new ReceiptMode(), Rig.Deliver, f.Clock);
            Sender = NewSender();
        }

        public static async Task<LateAsk> HeldAsync(bool mailbox)
        {
            var late = new LateAsk(mailbox);
            var sent = await late.Sender.SendAsync(Caller, new LiteSendInput(Machine, Target, "hi", Request: Req), default);
            Assert.Equal(mailbox ? LiteKind.Queued : LiteKind.Pending, sent.Kind);
            if (!mailbox) { Assert.Equal(LaneResult.HandedOff, await late.Rig.Lane.DeliverNextAsync(Target)); }
            late.f.Clock.Advance(ReplayStore.Lifetime + TimeSpan.FromSeconds(1));
            return late;
        }

        public AgentLiteSender NewSender()
        {
            var q = key.ExportParameters(false).Q;
            return new(new ReceiptMode(), this, _ => true, () => (new EcdsaEnvelopeSigner(key), [0x04, .. q.X!, .. q.Y!]), Static, f.Clock);
        }

        public void Restart(bool withoutKeyedDigest = false)
        {
            var records = Rig.Disk.Select(bytes => JsonNode.Parse(bytes)!.AsObject()).ToArray();
            if (withoutKeyedDigest) { Assert.Equal(1, records.Count(record => record.Remove("receiptDigest"))); }
            Rig.Dispose();
            Rig = Open(records.Select(r => r.Deserialize<DeliveryJournalRecord>(ProtocolJson.Options)!).ToArray());
            receiver = new(new ReceiptMode(), Rig.Deliver, f.Clock);
        }

        public async Task<(string Outcome, string? Code)> AskAsync(AgentLiteSender sender)
        {
            var reply = await sender.ReceiptAsync(Caller, Req, default);
            return (reply!.Outcome, reply.Code);
        }

        LaneRig Open(IEnumerable<DeliveryJournalRecord>? replay) => new(f, replay, !mailbox ? null : j =>
        {
            var doors = new Doors(); var readers = new ProvenReaderGate(doors); doors.Advertise(new(Target, f.ProcessId, f.ProcessAt.UtcTicks));
            var store = new MailboxStore(folder, j, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i, blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, _ => { }, f.Clock);
            return new MailboxDelivery(() => MessageDeliverySettings.All, _ => AgentKind.Copilot, _ => false, readers, store,
                new DoorbellRinger(store, j, new NoKeys(), f.Clock, _ => { }, new DeliveryGate(f.Clock)), j, _ => 1, _ => null, _ => new HashSet<Guid>());
        });

        public string Self => Wire.DeviceId(Static);
        public string Account => f.Account;
        public IReadOnlyList<PresenceEntry> Presence => [new(Machine, "node-b", "host", DateTimeOffset.UnixEpoch)];
        public async Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
        {
            var data = JsonSerializer.SerializeToNode(request)!.AsObject();
            var probe = (string?)data["text"] == "";
            if (probe && OlderSender) { data.Remove("dataSha256"); }
            var wire = JsonSerializer.SerializeToElement(data);
            if (probe) { Probes.Add(wire); }
            var ack = await receiver.ReceiveAsync(new LiteChannel(Self, "host", Static, peerId, account, true), wire, ct);
            if (probe) { Answers.Add(ack); }
            return ack;
        }

        public void Dispose() { Rig.Dispose(); key.Dispose(); if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }
}
