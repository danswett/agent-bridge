using AgentBridge.Host.Core.Watch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public class ReceiveHealthWatchTests
{
    static readonly DateTimeOffset T = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);

    sealed class Counters : IReceiveHealthCounters
    {
        public readonly List<ReceiveHealthReply> Replies = [];
        public IReadOnlyList<ReceiveHealthReply> Snapshot() => Replies.ToArray();
    }

    sealed class Rig
    {
        public readonly FakeTimeProvider Clock = new(T);
        public readonly Counters Counters = new();
        public readonly ReceiveHealthWatch Watch;

        public Rig() => Watch = new(Counters);
        public ReceiveHealthNotice? Evaluate() => Watch.Evaluate(Clock.GetUtcNow());

        public void Unconfirmed(int count = 3)
        {
            Counters.Replies.Clear();
            for (var i = 0; i < count; i++)
                Counters.Replies.Add(new(Clock.GetUtcNow(), AnswerOutcome.Unconfirmed));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Fewer_than_three_unconfirmed_replies_raise_nothing(int count)
    {
        var rig = new Rig();
        rig.Unconfirmed(count);
        Assert.Null(rig.Evaluate());
    }

    [Fact]
    public void Three_unconfirmed_replies_in_ten_minutes_raise_one_notice()
    {
        var rig = new Rig();
        rig.Counters.Replies.AddRange([
            new(T.AddMinutes(-9), AnswerOutcome.Unconfirmed),
            new(T.AddMinutes(-5), AnswerOutcome.Unconfirmed),
            new(T, AnswerOutcome.Unconfirmed),
        ]);
        var notice = Assert.IsType<ReceiveHealthNotice>(rig.Evaluate());
        Assert.False(notice.Final);
        Assert.Equal(TimeSpan.Zero, notice.InState);
        Assert.Null(rig.Evaluate());
    }

    [Theory]
    [InlineData(10, true)]
    [InlineData(11, false)]
    public void The_ten_minute_window_includes_its_boundary_but_not_older_replies(int oldestMinutes, bool noticed)
    {
        var rig = new Rig();
        rig.Counters.Replies.AddRange([
            new(T.AddMinutes(-oldestMinutes), AnswerOutcome.Unconfirmed),
            new(T.AddMinutes(-5), AnswerOutcome.Unconfirmed),
            new(T, AnswerOutcome.Unconfirmed),
        ]);
        Assert.Equal(noticed, rig.Evaluate() is not null);
    }

    [Fact]
    public void A_reply_one_tick_outside_the_window_does_not_count()
    {
        var rig = new Rig();
        rig.Unconfirmed(2);
        rig.Counters.Replies.Add(new(T.AddMinutes(-10).AddTicks(-1), AnswerOutcome.Unconfirmed));
        Assert.Null(rig.Evaluate());
    }

    [Theory]
    [InlineData(AnswerOutcome.Delivered)]
    [InlineData(AnswerOutcome.Refused)]
    [InlineData(AnswerOutcome.Busy)]
    public void A_confirmed_or_refused_reply_does_not_count_or_clear_other_failures(AnswerOutcome outcome)
    {
        var rig = new Rig();
        rig.Unconfirmed(2);
        rig.Counters.Replies.Add(new(T, outcome));
        Assert.Null(rig.Evaluate());
        rig.Counters.Replies.Add(new(T, AnswerOutcome.Unconfirmed));
        Assert.NotNull(rig.Evaluate());
    }

    [Fact]
    public void A_future_reply_does_not_count()
    {
        var rig = new Rig();
        rig.Unconfirmed(2);
        rig.Counters.Replies.Add(new(T.AddTicks(1), AnswerOutcome.Unconfirmed));
        Assert.Null(rig.Evaluate());
    }

    [Fact]
    public void An_ongoing_episode_waits_thirty_minutes_between_notices()
    {
        var rig = new Rig();
        rig.Unconfirmed();
        Assert.NotNull(rig.Evaluate());
        rig.Clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        rig.Unconfirmed();
        Assert.Null(rig.Evaluate());
        rig.Clock.Advance(TimeSpan.FromTicks(1));
        var notice = Assert.IsType<ReceiveHealthNotice>(rig.Evaluate());
        Assert.False(notice.Final);
        Assert.Equal(TimeSpan.FromMinutes(30), notice.InState);
    }

    [Fact]
    public void An_ongoing_episode_gets_three_notices_then_one_final_notice_then_silence()
    {
        var rig = new Rig();
        var notices = new List<ReceiveHealthNotice>();
        for (var i = 0; i < 8; i++)
        {
            rig.Unconfirmed();
            if (rig.Evaluate() is { } notice) notices.Add(notice);
            rig.Clock.Advance(TimeSpan.FromMinutes(30));
        }
        Assert.Equal([false, false, false, true], notices.Select(n => n.Final));
        Assert.Equal(TimeSpan.FromMinutes(90), notices[^1].InState);
    }

    [Fact]
    public void Recovery_clears_the_cap_and_a_later_episode_starts_fresh()
    {
        var rig = new Rig();
        for (var i = 0; i < 4; i++)
        {
            rig.Unconfirmed();
            Assert.NotNull(rig.Evaluate());
            rig.Clock.Advance(TimeSpan.FromMinutes(30));
        }
        rig.Unconfirmed();
        Assert.Null(rig.Evaluate());
        rig.Unconfirmed(2);
        Assert.Null(rig.Evaluate());
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        rig.Unconfirmed();
        var notice = Assert.IsType<ReceiveHealthNotice>(rig.Evaluate());
        Assert.False(notice.Final);
        Assert.Equal(TimeSpan.Zero, notice.InState);
    }

    [Fact]
    public void Old_failures_expire_even_when_the_counter_snapshot_keeps_them()
    {
        var rig = new Rig();
        rig.Unconfirmed();
        Assert.NotNull(rig.Evaluate());
        rig.Clock.Advance(TimeSpan.FromMinutes(10) + TimeSpan.FromTicks(1));
        Assert.Null(rig.Evaluate());
        rig.Unconfirmed();
        Assert.NotNull(rig.Evaluate());
    }
}
