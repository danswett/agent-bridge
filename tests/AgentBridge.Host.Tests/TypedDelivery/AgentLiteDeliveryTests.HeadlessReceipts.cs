using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Inbox.Contract;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

namespace AgentBridge.Host.Tests;

// #8018, state only: mail to an inbox-owned (headless) session never enters the lane, so a receipt asked after the receiver's 150 s replay
// memory, or after its restart, found no record and answered a bare `unknown`. The inbox store's own record now answers the state. It
// cannot prove the text (it keeps a digest of the framed text and drops the body at the turn's end), so the answer never carries a digest.
public sealed partial class AgentLiteDeliveryTests
{
    [Theory]
    [InlineData("queued", "unknown", "lookup:unproven:queued")]
    [InlineData("provider-admitted", "unknown", "lookup:unproven:queued")]
    [InlineData("runtime-ingested", "unknown", "lookup:unproven:delivered")]
    [InlineData("applied", "unknown", "lookup:unproven:delivered")]
    [InlineData("processed", "unknown", "lookup:unproven:delivered")]
    [InlineData("reconciling", "unconfirmed", null)]
    [InlineData("target-ended", "unknown", null)] // a no-effect end is not held: nothing is said of it, as before
    public async Task A_late_receipt_for_a_headless_target_tells_the_inboxs_state_and_never_proves_the_text(string became, string outcome, string? code)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the inbox store is DPAPI-sealed
        using var ask = new HeadlessAsk();
        Assert.Equal(LiteKind.Queued, (await ask.Sender.SendAsync(LateAsk.Caller, new LiteSendInput(LateAsk.Machine, Target, "hi", Request: Req), default)).Kind);
        ask.Become(became);
        ask.RestartAfterTheReplayMemory();

        var reply = await ask.Sender.ReceiptAsync(LateAsk.Caller, Req, default);

        Assert.Equal((outcome, code), (reply!.Outcome, reply.Code));
        // The probe named the right digest, and the answer still lends none: this record cannot show the text.
        Assert.Equal(Digest("hi"), ask.Probes[^1].GetProperty("dataSha256").GetString());
        Assert.Null(ask.Answers[^1].DataSha256);
        Assert.Equal(became == "target-ended" ? "unknown" : "receipt", ask.Answers[^1].Status);
    }

    // Only the principal that sent it, to the target it named, under the account it signed for, learns what the inbox holds.
    [Fact]
    public async Task Another_sender_target_or_account_asking_about_the_request_learns_nothing_from_the_inbox()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var ask = new HeadlessAsk("acct");
        Assert.Equal(LiteKind.Queued, (await ask.Deliver.DeliverAsync(Envelope("hi"), "hi", default)).Outcome);
        ILiteReceiptRecord record = ask.Deliver;
        Assert.Equal(LiteKind.Queued, record.Recorded(Envelope("hi"))!.Outcome);
        Assert.Equal(LiteKind.Queued, record.Recorded(Envelope("hi", target: HomeAssistant.HaContract.NodeId(Target)))!.Outcome);
        Assert.False(record.Proves(Envelope("hi"), Digest("hi")));
        Assert.Null(record.Recorded(Envelope("hi", session: "another-session")));
        Assert.Null(record.Recorded(Envelope("hi", sender: "ANOTHER")));
        Assert.Null(record.Recorded(Envelope("hi", target: "aaaaaaaa-aaaa-aaaa-bbbb-bbbbbbbbbbbb")));
        var signed = Envelope("hi");
        Assert.Null(record.Recorded(signed with { Body = signed.Body with { Account = "another-account" } }));
        Assert.Null(record.Recorded(Envelope("hi", request: Guid.NewGuid().ToString("D"))));
    }

    // A host that never ran a headless session keeps no inbox folder, and one signed in to an account with no store keeps none for it:
    // a probe answers as it always did and creates nothing.
    [Theory, InlineData(false), InlineData(true)]
    public void A_receipt_probe_never_creates_an_inbox_store(bool anotherAccountsStore)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var ask = new HeadlessAsk("acct", owned: false);
        if (anotherAccountsStore) { ask.Account = "another-account"; Assert.NotNull(ask.Inbox.OrCreate()); ask.Account = "acct"; }
        var before = Directory.Exists(ask.Root) ? Directory.GetFileSystemEntries(ask.Root, "*", SearchOption.AllDirectories).Length : -1;

        Assert.Null(((ILiteReceiptRecord)ask.Deliver).Recorded(Envelope("hi")));
        Assert.Null(ask.Inbox.Existing());

        Assert.Equal(before, Directory.Exists(ask.Root) ? Directory.GetFileSystemEntries(ask.Root, "*", SearchOption.AllDirectories).Length : -1);
        Assert.False(File.Exists(InboxStore.FileOf(ask.Root, "acct")));
        Assert.Equal(anotherAccountsStore, before > 0); // with no store at all, not even the inbox folder exists
    }

    // The lane's record of a request is its own: it answers, whatever the inbox may also hold under that id.
    [Fact]
    public async Task A_request_the_lane_holds_is_answered_by_the_lane_not_the_inbox()
    {
        var f = new Fixture(); f.Launch(LaunchProtocol.Ask);
        using var lane = Composition(f);
        var asked = 0;
        var deliver = new LiteDeliver([new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => () => true, () => f.Account)
        {
            Composition = lane,
            InboxRecord = (_, _, _, _) => { asked++; return (Target, new LiteDelivery(true, null) { Outcome = LiteKind.Delivered }); },
        };
        ILiteReceiptRecord record = deliver;
        Assert.Equal(LiteKind.Delivered, record.Recorded(Envelope("hi"))!.Outcome); // not in the lane: the inbox's
        Assert.Equal(LiteKind.Pending, (await deliver.DeliverAsync(Envelope("hi"), "hi", default)).Outcome);
        asked = 0;
        Assert.Equal(LiteKind.Pending, record.Recorded(Envelope("hi"))!.Outcome);
        Assert.Equal(0, asked);
    }

    // LiteComposition.Create needs a live host to call, so this pins the wiring as LaneNoticeSinkTests does: the host hands the inbox's
    // record to the composition, and the composition to the deliverer. Without either, every test here passes and no host answers.
    [Fact]
    public void The_host_hands_the_inbox_record_to_the_receivers_deliverer()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        string Source(params string[] path) => File.ReadAllText(Path.Combine([root.FullName, "src", "AgentBridge.Host", .. path]));
        Assert.Contains("InboxReply = inboxReply, InboxRecord = inboxRecord,", Source("Lite", "LiteReplyGate.cs"));
        Assert.Contains("inboxDelivery.ReplyAsync, diagnosticsJournal, inboxDelivery.Recorded);", Source("Program.cs"));
    }

    // A sending host's real AgentLiteSender wired to this host's receiver, whose target the inbox owns: a real store under a private root.
    sealed class HeadlessAsk : ILiteLink, IDisposable
    {
        static readonly byte[] Static = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
        readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        readonly Fixture f = new();
        LiteReceiver receiver = null!;
        public readonly string Root = Path.Combine(Path.GetTempPath(), "ab-headless-receipt-" + Guid.NewGuid().ToString("N"));
        public HostInbox Inbox = null!;
        public LiteDeliver Deliver = null!;
        public readonly AgentLiteSender Sender;
        public readonly List<JsonElement> Probes = [];
        public readonly List<LiteAck> Answers = [];
        public string Account { get => f.Account; set => f.Account = value; }

        public HeadlessAsk(string? account = null, bool owned = true)
        {
            f.Account = account ?? new string('a', 32);
            f.Launch(LaunchProtocol.Ask);
            Open();
            if (owned) { Assert.Null(Inbox.OrCreate()!.SetOwner(Target, InputOwner.Legacy, InputOwner.Inbox)); }
            var q = key.ExportParameters(false).Q;
            Sender = new(new ReceiptMode(), this, _ => true, () => (new EcdsaEnvelopeSigner(key), [0x04, .. q.X!, .. q.Y!]), Static, f.Clock);
        }

        void Open()
        {
            Inbox = new HostInbox(Root, () => f.Account, f.Clock.GetUtcNow);
            var delivery = new HostInboxDelivery(Inbox, () => f.Account, () => null, (_, _) => Task.FromResult(true), f.Clock.GetUtcNow, f.Log.Add);
            Deliver = new([new ForcedAskGate(f)], f, f, f, f.Log.Add, f.Clock, _ => () => true, () => f.Account)
            { InputOwnership = new InboxOwned(Target), InboxReply = delivery.ReplyAsync, InboxRecord = delivery.Recorded };
            receiver = new(new ReceiptMode(), Deliver, f.Clock);
        }

        // Moves the stored receipt as a keeper would, to the state named (inbox-contract section 3).
        public void Become(string state)
        {
            var store = Inbox.OrCreate()!;
            var id = Guid.Parse(Req);
            void To(Receipt next) => Assert.Null(store.Transition(id, store.Outcome(id)!.Value.Revision, next));
            ReceiptState[] path = state switch
            {
                "provider-admitted" => [ReceiptState.ProviderAdmitted],
                "runtime-ingested" => [ReceiptState.ProviderAdmitted, ReceiptState.RuntimeIngested],
                "applied" => [ReceiptState.RuntimeIngested, ReceiptState.Applied],
                "processed" => [ReceiptState.RuntimeIngested, ReceiptState.Processed],
                "target-ended" => [ReceiptState.TargetEnded],
                _ => [],
            };
            foreach (var next in path) { To(new Receipt(next)); }
            if (state == "reconciling") { To(new Receipt(ReceiptState.ProviderAdmitted)); To(new Receipt(ReceiptState.ProviderAdmitted).Uncertain("timeout")); }
        }

        public void RestartAfterTheReplayMemory()
        {
            f.Clock.Advance(ReplayStore.Lifetime + TimeSpan.FromSeconds(1));
            Inbox.Dispose();
            Open();
        }

        public string Self => Wire.DeviceId(Static);
        string ILiteLink.Account => f.Account;
        public IReadOnlyList<PresenceEntry> Presence => [new(LateAsk.Machine, "node-b", "host", DateTimeOffset.UnixEpoch)];
        public async Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
        {
            var wire = JsonSerializer.SerializeToElement(request);
            var probe = wire.GetProperty("text").GetString() == "";
            if (probe) { Probes.Add(wire); }
            var ack = await receiver.ReceiveAsync(new LiteChannel(Self, "host", Static, peerId, account, true), wire, ct);
            if (probe) { Answers.Add(ack); }
            return ack;
        }

        public void Dispose()
        {
            Inbox.Dispose(); key.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(Root)) { Directory.Delete(Root, true); }
        }
    }
}
