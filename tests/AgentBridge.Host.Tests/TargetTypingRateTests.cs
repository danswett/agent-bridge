using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed class TargetTypingRateTests
{
    sealed class Clock : TimeProvider
    {
        DateTimeOffset utc = DateTimeOffset.UnixEpoch.AddDays(1);
        long timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => timestamp;
        public override DateTimeOffset GetUtcNow() => utc;
        public void CorrectUtc(TimeSpan correction) => utc += correction;
        public void Advance(TimeSpan elapsed) { timestamp += elapsed.Ticks; utc += elapsed; }
    }

    [Theory]
    [InlineData(-60)]
    [InlineData(60)]
    public async Task Clock_corrections_neither_starve_a_51_message_backlog_nor_release_its_handoff_window_early(int correctionMinutes)
    {
        const string target = "target";
        var clock = new Clock();
        using var journal = new DeliveryJournal(new byte[32], _ => { }, Assert.Fail);
        var sent = new List<string>();
        var scheduler = new DeliveryLaneScheduler(journal, new DeliveryGate(clock), _ => (true, true),
            (_, _, _) => throw new InvalidOperationException("dispatcher required"), _ => Assert.Fail("unexpected notice"), clock)
        {
            BatchDispatch = true,
            Dispatch = (request, _) =>
            {
                Assert.True(request.StillCurrent!());
                var frame = request.HandoffText!();
                sent.AddRange(DeliveryEnvelope.Parse(target, frame, journal.VerifyHandoff)
                    .Where(entry => entry.Header is not null).Select(entry => entry.Header!.Id));
                return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered));
            },
        };
        for (var i = 0; i < TargetTypingRate.MaxPerMinute; i++)
        { Assert.True(scheduler.TypingRate.Allows(target, spend: true)); }
        var sender = new DeliverySender("agent");
        var ids = Enumerable.Range(0, 51).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        { Assert.Equal(DeliveryOfferState.Pending, scheduler.Offer(id, target, sender, "queued", () => true).State); }

        clock.CorrectUtc(TimeSpan.FromMinutes(correctionMinutes));
        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Equal(LaneResult.Waiting, await scheduler.DeliverNextAsync(target));
        Assert.Empty(sent);
        Assert.All(ids, id => Assert.Equal(DeliveryOfferState.Pending, scheduler.Query(id, target, sender).State));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.HandedOff, await scheduler.DeliverNextAsync(target));
        Assert.Equal(ids.Select(id => id.ToString("D")), sent);
        Assert.All(ids, id => Assert.Equal(DeliveryOfferState.Delivered, scheduler.Query(id, target, sender).State));
        Assert.False(scheduler.HasPending(target));
    }

    [Fact]
    public void Slots_expire_individually_at_one_elapsed_minute_and_observation_does_not_spend_them()
    {
        var clock = new Clock();
        var rate = new TargetTypingRate(clock);
        Assert.True(rate.Allows("target", spend: true));
        clock.Advance(TimeSpan.FromSeconds(30));
        for (var i = 1; i < TargetTypingRate.MaxPerMinute; i++)
        { Assert.True(rate.Allows("target", spend: true)); }

        clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        Assert.False(rate.Allows("target"));
        Assert.True(rate.Allows("other", spend: true));
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.True(rate.Allows("target"));
        Assert.True(rate.Allows("target"));
        Assert.True(rate.Allows("target", spend: true));
        Assert.False(rate.Allows("target", spend: true));

        clock.Advance(TimeSpan.FromSeconds(30));
        for (var i = 1; i < TargetTypingRate.MaxPerMinute; i++)
        { Assert.True(rate.Allows("target", spend: true)); }
        Assert.False(rate.Allows("target"));
    }
}
