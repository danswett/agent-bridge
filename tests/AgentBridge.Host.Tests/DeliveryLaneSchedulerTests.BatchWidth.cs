using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Copilot;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using Xunit;

// #5397 sizing evidence (docs/design/batching-launch-width.md, slice 1): what one idle boundary types today at each launch width.
public sealed partial class DeliveryLaneSchedulerTests
{
    static readonly AgentPrincipal Peer = new("SENDER", "add", "sess-9", "inst", "cred", "copilot", "launcher");
    const string MaxSeq = "q9223372036854775807";

    // The fit the real reader gives an empty idle Copilot box at this width, in a viewport this many screen rows tall (#6110).
    static Func<string, bool> Composer(int width, int height)
    {
        string[] box = ["\u257B" + new string('\u2584', width - 1), "\u2503 ", "\u2579" + new string('\u2580', width - 1),
            " Interactive \u00B7 / commands \u00B7 ? help"];
        var (read, problem, _, _) = CopilotInputBoxReader.Read([.. Enumerable.Repeat("", height - box.Length), .. box]);
        Assert.Null(problem);
        return CopilotInputBoxReader.Fit(read!)!;
    }

    // A frame's header is one unbroken word, wrapped hard at the width: two frames need two rows at 160 columns but four at 100.
    [Theory]
    [InlineData(100, 4, 0)]
    [InlineData(100, 5, 1)]
    [InlineData(100, 6, 1)]
    [InlineData(100, 12, 2)]
    [InlineData(160, 4, 1)]
    [InlineData(160, 6, 2)]
    [InlineData(200, 4, 1)]
    [InlineData(200, 6, 2)]
    public async Task Journal_batching_types_only_the_frames_the_launch_width_composer_fits_and_keeps_the_rest_queued(int width, int height, int fits)
    {
        var fit = Composer(width, height);
        using var f = new Fake(dispatch: true, batch: true) { ComposerFit = fit };
        var agent = new DeliverySender("agent");
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        foreach (var id in ids) { Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(id, "target", agent, "x", () => true).State); }
        // Each member is sized as its own journal frame with the longest sequence stamp, plus the two-space separator.
        var frames = ids.Select(id => DeliveryEnvelope.Format(new(agent.From, id.ToString("D"), MaxSeq, f.Clock.GetUtcNow(), "normal", 0), "x")).ToArray();
        Assert.Equal(fits, !fit(frames[0]) ? 0 : !fit(frames[0] + "  " + frames[1]) ? 1 : 2);
        var result = await f.Next();
        if (fits == 0)
        {
            // One usable row at 100 columns cannot show even one framed offer: the head is refused once and nothing is typed.
            Assert.Equal(LaneResult.Waiting, result);
            Assert.Equal((DeliveryOfferState.Refused, "tooLargeToVerify"),
                (f.Scheduler.Query(ids[0], "target", agent).State, f.Scheduler.Query(ids[0], "target", agent).Code));
            Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(ids[1], "target", agent).State);
            Assert.Equal(0, f.Dispatches);
            return;
        }
        Assert.Equal(LaneResult.HandedOff, result);
        Assert.Equal(ids.Take(fits).Select(id => id.ToString("D")), f.Sent.Select(h => h.Id));
        Assert.True(fit(f.LastFrame!));
        if (fits == 1)
        {
            // The one-message-per-boundary symptom: the second offer waits, whole, for the next idle boundary.
            Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Query(ids[1], "target", agent).State);
            Assert.Equal(LaneResult.HandedOff, await f.Next());
        }
        Assert.Equal(3 - fits, f.Dispatches);
        Assert.All(ids, id => Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", agent).State));
        Assert.Equal(ids.Select(id => id.ToString("D")), f.Sent.Select(h => h.Id));
        Assert.False(f.Scheduler.HasPending("target"));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(-1, 1)]
    public async Task Journal_members_are_sized_with_the_longest_sequence_stamp_to_the_exact_budget(int slack, int typed)
    {
        using var f = new Fake(dispatch: true, batch: true);
        var agent = new DeliverySender("agent");
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        foreach (var id in ids) { f.Scheduler.Offer(id, "target", agent, "x", () => true); }
        int Frame(Guid id, string seq) => Encoding.UTF8.GetByteCount(DeliveryEnvelope.Format(
            new(agent.From, id.ToString("D"), seq, f.Clock.GetUtcNow(), "normal", 0), "x"));
        var exact = Frame(ids[0], MaxSeq) + 2 + Frame(ids[1], MaxSeq);
        // Sizing with the first stamp a lane gets would let a third of a row more through than can ever be shown.
        Assert.True(Frame(ids[0], "q1") + 2 + Frame(ids[1], "q1") <= exact - 1);
        f.ComposerBudget = exact + slack;
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(ids.Take(typed).Select(id => id.ToString("D")), f.Sent.Select(h => h.Id));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(-1, 1)]
    public async Task One_Lite_frame_is_reserved_per_batch_and_bodies_count_in_utf8_bytes_to_the_exact_budget(int slack, int typed)
    {
        using var f = new Fake(dispatch: true, batch: true);
        var agent = new DeliverySender("agent");
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid()];
        string[] bodies = ["h\u00E9llo", "w\u00F6rld \u2713"];
        for (var i = 0; i < ids.Length; i++)
        { Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(ids[i], "target", agent, bodies[i], () => true, verifiedPrincipal: Peer).State); }
        // The reservation carries both optional markers once for the batch; each body adds only its own bytes and one separator.
        var reserved = LiteDeliver.FramedBytes(Peer, ids[0].ToString("D"), "");
        Assert.Equal(Encoding.UTF8.GetByteCount($"[{Product.Name} \u00B7 from an agent on SENDER \u00B7 session sess-9 \u00B7 request {ids[0]:D}" +
            " \u00B7 STALE: sent 16:00 PT, a newer message from this sender was delivered first \u00B7 send time not given" +
            " \u00B7 not typed by your user] "), reserved);
        var exact = reserved + Encoding.UTF8.GetByteCount(bodies[0]) + 2 + Encoding.UTF8.GetByteCount(bodies[1]);
        Assert.True(exact - reserved > bodies.Sum(b => b.Length) + 2);
        f.ComposerBudget = exact + slack;
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(string.Join("  ", bodies.Take(typed)), f.LastFrame);
        Assert.Equal(typed == 2 ? DeliveryOfferState.Delivered : DeliveryOfferState.Pending, f.Scheduler.Query(ids[1], "target", agent).State);
    }

    [Fact]
    public async Task A_batch_never_joins_offers_across_principals_or_from_Lite_into_journal_framing()
    {
        using var f = new Fake(dispatch: true, batch: true);
        var agent = new DeliverySender("agent");
        Guid[] ids = [Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()];
        f.Scheduler.Offer(ids[0], "target", agent, "first", () => true, verifiedPrincipal: Peer);
        f.Scheduler.Offer(ids[1], "target", agent, "second", () => true, verifiedPrincipal: Peer with { Session = "sess-10" });
        f.Scheduler.Offer(ids[2], "target", agent, "third", () => true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal("first", f.LastFrame);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal("second", f.LastFrame);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(ids[2].ToString("D"), Assert.Single(f.Sent).Id);
        Assert.All(ids, id => Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(id, "target", agent).State));
    }
}
