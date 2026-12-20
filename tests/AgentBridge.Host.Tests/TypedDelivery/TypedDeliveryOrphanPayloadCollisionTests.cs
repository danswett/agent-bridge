using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5673 S8: a host that died between saving a payload and its Enqueued record left the payload as the original's only proof.
// A colliding offer that a recording exit turned away (a stopped lane, a composer it would not fit) once journaled a Refused
// record bound to itself first, so the original's reoffer was answered as another offer and was never typed.
public sealed class TypedDeliveryOrphanPayloadCollisionTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "orphan-collision-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    [WindowsTheory]
    [InlineData(LiteCodes.LaneStopped)]
    [InlineData("tooLargeToVerify")]
    public async Task A_colliding_offer_refused_before_an_orphan_payload_recovers_records_nothing_and_the_original_types_once(string exit)
    {
        using var host = new Orphan(root);
        var conflict = host.Original with { Body = "a changed body" };
        var refused = host.Lane.Offer(conflict.Request, "s1", conflict.Sender, conflict.Body, () => true, durable: conflict,
            admitting: () => exit != LiteCodes.LaneStopped, composerFit: _ => exit != "tooLargeToVerify");
        Assert.Equal(DeliveryOfferState.Refused, refused.State);
        Assert.Empty(host.Lines);
        await host.OriginalTypesOnce();
    }

    [WindowsTheory]
    [InlineData("body", true)]
    [InlineData("body", false)]
    [InlineData("sender", true)]
    [InlineData("sender", false)]
    [InlineData("target", true)]
    [InlineData("target", false)]
    public async Task An_offer_that_disagrees_with_its_matching_orphan_payload_is_refused_unrecorded_and_the_original_types_once(string mismatch, bool admitting)
    {
        using var host = new Orphan(root);
        var target = mismatch == "target" ? "another-session" : host.Original.Target;
        var sender = mismatch == "sender" ? new DeliverySender("agent:impostor") : host.Original.Sender;
        var body = mismatch == "body" ? "a changed body" : host.Original.Body;
        var refused = host.Lane.Offer(host.Original.Request, target, sender, body, () => true,
            durable: host.Original, admitting: () => admitting);
        Assert.Equal(DeliveryOfferState.Refused, refused.State);
        Assert.Empty(host.Lines);
        await host.OriginalTypesOnce();
    }

    // LiteDeliver offers no durable binding when the target's process incarnation is unreadable. Such an offer cannot be
    // matched against the saved payload, so it is refused unrecorded whatever it carries: queued or refused, its record
    // would answer the original's durable reoffer as another offer.
    [WindowsTheory]
    [InlineData("a changed body", true)]
    [InlineData("a changed body", false)]
    [InlineData("the original body", true)]
    public async Task An_offer_with_no_durable_binding_for_an_orphan_payload_is_refused_unrecorded_and_the_original_types_once(string body, bool admitting)
    {
        using var host = new Orphan(root);
        var refused = host.Lane.Offer(host.Original.Request, "s1", host.Original.Sender, body, () => true, admitting: () => admitting);
        Assert.Equal(DeliveryOfferState.Refused, refused.State);
        Assert.Empty(host.Lines);
        await host.OriginalTypesOnce();
    }

    [WindowsTheory]
    [InlineData("a changed body")]
    [InlineData("the original body")]
    public async Task An_offer_for_an_orphan_payload_that_cannot_be_read_yet_is_refused_unrecorded_and_the_original_types_once(string body)
    {
        using var host = new Orphan(root);
        var offer = host.Original with { Body = body };
        var file = Path.Combine(root, "delivery-queue", offer.Request.ToString("N") + ".bin");
        using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var refused = host.Lane.Offer(offer.Request, "s1", offer.Sender, offer.Body, () => true, durable: offer, admitting: () => false);
            Assert.Equal(DeliveryOfferState.Refused, refused.State);
        }
        Assert.Empty(host.Lines);
        await host.OriginalTypesOnce();
    }

    sealed class Orphan : IDisposable
    {
        readonly List<string> typed = [];
        readonly DeliveryJournal journal;
        public readonly List<byte[]> Lines = [];
        public readonly DeliveryQueueItem Original;
        public readonly DeliveryLaneScheduler Lane;

        public Orphan(string root)
        {
            var time = new FakeTimeProvider();
            var queue = new DeliveryQueueStore(root);
            Original = new(Guid.NewGuid(), "s1", "s1", new("agent:sender"), "the original body", "account",
                new(42, DateTimeOffset.UnixEpoch), time.GetUtcNow());
            Assert.True(queue.Save(Original));
            journal = new DeliveryJournal(new byte[32], Lines.Add, _ => { });
            Lane = new DeliveryLaneScheduler(journal, new DeliveryGate(time), _ => (true, true), (_, _, _) => Task.CompletedTask, _ => { }, time)
            {
                Dispatch = (r, _) => { typed.Add(r.HandoffText!()); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); },
                QueueStore = queue,
            };
        }

        public async Task OriginalTypesOnce()
        {
            Assert.Equal(DeliveryOfferState.Queued, Lane.Offer(Original.Request, "s1", Original.Sender, Original.Body, () => true, durable: Original).State);
            Assert.Equal(LaneResult.HandedOff, await Lane.DeliverNextAsync("s1"));
            Assert.Contains(Original.Body, Assert.Single(typed), StringComparison.Ordinal);
        }

        public void Dispose() => journal.Dispose();
    }
    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        // The payload store protects each message with DPAPI.
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "the delivery queue requires DPAPI"; } }
    }
}
