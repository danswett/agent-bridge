using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5673 S8: a host that died between saving a payload and its Enqueued record left the payload as the original's only proof.
// A colliding offer that a recording exit turned away (a stopped lane, a composer it would not fit) once journaled a Refused
// record bound to itself first, so the original's reoffer was answered as another offer and was never typed.
public sealed class OrphanPayloadCollisionTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "orphan-collision-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    [WindowsTheory]
    [InlineData(LiteCodes.LaneStopped)]
    [InlineData("tooLargeToVerify")]
    public async Task A_colliding_offer_refused_before_an_orphan_payload_recovers_records_nothing_and_the_original_types_once(string exit)
    {
        var time = new FakeTimeProvider();
        var queue = new DeliveryQueueStore(root);
        var original = new DeliveryQueueItem(Guid.NewGuid(), "s1", "s1", new("agent:sender"), "the original body", "account",
            new(42, DateTimeOffset.UnixEpoch), time.GetUtcNow());
        Assert.True(queue.Save(original));
        var lines = new List<byte[]>();
        using var journal = new DeliveryJournal(new byte[32], lines.Add, _ => { });
        var typed = new List<string>();
        var lane = new DeliveryLaneScheduler(journal, new DeliveryGate(time), _ => (true, true), (_, _, _) => Task.CompletedTask, _ => { }, time)
        {
            Dispatch = (r, _) => { typed.Add(r.HandoffText!()); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); },
            QueueStore = queue,
        };

        var conflict = original with { Body = "a changed body" };
        var refused = lane.Offer(conflict.Request, "s1", conflict.Sender, conflict.Body, () => true, durable: conflict,
            admitting: () => exit != LiteCodes.LaneStopped, composerFit: _ => exit != "tooLargeToVerify");
        Assert.Equal(DeliveryOfferState.Refused, refused.State);
        Assert.Empty(lines);

        Assert.Equal(DeliveryOfferState.Queued, lane.Offer(original.Request, "s1", original.Sender, original.Body, () => true, durable: original).State);
        Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync("s1"));
        Assert.Contains(original.Body, Assert.Single(typed), StringComparison.Ordinal);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        // The payload store protects each message with DPAPI.
        public WindowsTheoryAttribute() { if (!OperatingSystem.IsWindows()) { Skip = "the delivery queue requires DPAPI"; } }
    }
}
