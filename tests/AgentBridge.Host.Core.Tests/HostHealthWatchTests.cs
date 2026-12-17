using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Watch;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public class HostHealthWatchTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(-8));
    readonly FakeTimeProvider clock = new(Start);
    readonly HostHealthWatch watch = new();

    IReadOnlyList<HostHealthNotice> Evaluate(double? cpu = 85, UpdateRelease? updates = null) =>
        watch.Evaluate(new ProcessLoadReport(clock.GetUtcNow(), new MachineLoad(4, cpu, null),
            new Dictionary<string, SessionLoad>()), updates, clock.GetUtcNow());

    [Fact]
    public void Cpu_below_eighty_five_percent_for_ten_minutes_raises_nothing()
    {
        Assert.Empty(Evaluate(84));
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Empty(Evaluate(84));
    }

    [Fact]
    public void Cpu_at_the_limit_waits_five_minutes_and_repeats_no_sooner_than_thirty_minutes()
    {
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromMinutes(1));
        var first = Assert.Single(Evaluate());
        Assert.Equal(HostHealthRule.Cpu, first.Rule);
        Assert.Equal(TimeSpan.FromMinutes(5), first.InState);
        Assert.False(first.Final);
        clock.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromTicks(1));
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromTicks(1));
        Assert.Single(Evaluate());
    }

    [Fact]
    public void Cpu_sends_three_notices_then_one_final_notice_then_stays_silent()
    {
        Evaluate(92);
        clock.Advance(TimeSpan.FromMinutes(5));
        var notices = new List<HostHealthNotice>();
        for (var i = 0; i < 7; i++)
        {
            notices.AddRange(Evaluate(92));
            clock.Advance(TimeSpan.FromMinutes(30));
        }
        Assert.Equal([false, false, false, true], notices.Select(n => n.Final));
        Assert.Equal(TimeSpan.FromMinutes(95), notices[^1].InState);
        Assert.Contains("no further reminders", notices[^1].Text);
        Assert.Empty(Evaluate(84));
        Assert.Empty(Evaluate(92));
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.False(Assert.Single(Evaluate(92)).Final);
    }

    [Fact]
    public void A_dip_below_the_limit_starts_a_fresh_five_minute_episode()
    {
        Evaluate();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(Evaluate());
        Assert.Empty(Evaluate(84));
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromMinutes(1));
        var notice = Assert.Single(Evaluate());
        Assert.Equal(TimeSpan.FromMinutes(5), notice.InState);
        Assert.False(notice.Final);
    }

    [Fact]
    public void A_missing_sample_raises_nothing_and_breaks_the_cpu_episode()
    {
        Evaluate();
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Empty(watch.Evaluate(null, null, clock.GetUtcNow()));
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(HostHealthRule.Cpu, Assert.Single(Evaluate()).Rule);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void An_unknown_or_nonfinite_cpu_reading_cannot_extend_a_high_cpu_episode(double? cpu)
    {
        Evaluate();
        clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Empty(Evaluate(cpu));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(Evaluate());
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Single(Evaluate());
    }

    [Theory]
    [InlineData(-31)]
    [InlineData(1)]
    public void An_old_or_future_sample_is_not_evidence_of_current_high_cpu(int offsetSeconds)
    {
        Evaluate();
        clock.Advance(TimeSpan.FromMinutes(5));
        var sample = new ProcessLoadReport(clock.GetUtcNow().AddSeconds(offsetSeconds),
            new MachineLoad(4, 92, null), new Dictionary<string, SessionLoad>());
        Assert.Empty(watch.Evaluate(sample, null, clock.GetUtcNow()));
        Assert.Empty(Evaluate());
    }

    [Fact]
    public void A_pending_version_waits_sixty_minutes_and_is_not_repeated()
    {
        var release = new UpdateRelease("2.0", null, null);
        Assert.Empty(Evaluate(0, release));
        clock.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromTicks(1));
        Assert.Empty(Evaluate(0, release));
        clock.Advance(TimeSpan.FromTicks(1));
        var notice = Assert.Single(Evaluate(0, release));
        Assert.Equal(HostHealthRule.PendingUpdate, notice.Rule);
        Assert.Equal(TimeSpan.FromMinutes(60), notice.InState);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(Evaluate(0, release with { Notes = "new notes" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_pending_version_notifies_once_even_when_the_load_sample_is_missing_or_stale(bool missing)
    {
        var release = new UpdateRelease("2.0", null, null);
        ProcessLoadReport? sample = missing ? null : new ProcessLoadReport(Start.AddSeconds(-31),
            new MachineLoad(4, 92, null), new Dictionary<string, SessionLoad>());
        Assert.Empty(watch.Evaluate(sample, release, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromMinutes(60) - TimeSpan.FromTicks(1));
        Assert.Empty(watch.Evaluate(sample, release, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromTicks(1));
        var notice = Assert.Single(watch.Evaluate(sample, release, clock.GetUtcNow()));
        Assert.Equal(HostHealthRule.PendingUpdate, notice.Rule);
        Assert.Equal(TimeSpan.FromMinutes(60), notice.InState);
        Assert.False(notice.Final);
        Assert.Empty(watch.Evaluate(sample, release, clock.GetUtcNow()));
        clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty(watch.Evaluate(sample, release, clock.GetUtcNow()));
        Assert.Empty(Evaluate(0, release));
    }

    [Fact]
    public void A_new_pending_version_starts_its_own_sixty_minute_wait()
    {
        var release = new UpdateRelease("2.0", null, null);
        Evaluate(0, release);
        clock.Advance(TimeSpan.FromMinutes(60));
        Assert.Single(Evaluate(0, release));
        var newer = release with { Version = "2.1" };
        Assert.Empty(Evaluate(0, newer));
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Empty(Evaluate(0, newer));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Single(Evaluate(0, newer));
    }

    [Fact]
    public void Clearing_a_pending_update_discards_its_episode()
    {
        var release = new UpdateRelease("2.0", null, null);
        Evaluate(0, release);
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Empty(Evaluate(0));
        Assert.Empty(Evaluate(0, release));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Empty(Evaluate(0, release));
        clock.Advance(TimeSpan.FromMinutes(59));
        Assert.Single(Evaluate(0, release));
    }

    [Fact]
    public void Cpu_and_update_notices_are_independent_and_text_contains_only_host_built_words_and_durations()
    {
        var release = new UpdateRelease("private-version", "private-title", "private-url");
        Evaluate(0, release);
        clock.Advance(TimeSpan.FromMinutes(55));
        Evaluate(updates: release);
        clock.Advance(TimeSpan.FromMinutes(5));
        var notices = Evaluate(updates: release);
        Assert.Equal([HostHealthRule.Cpu, HostHealthRule.PendingUpdate], notices.Select(n => n.Rule));
        Assert.Contains("5 minutes", notices[0].Text);
        Assert.Contains("60 minutes", notices[1].Text);
        foreach (var notice in notices)
        {
            Assert.DoesNotContain("private", notice.Text);
            Assert.DoesNotContain("2026", notice.Text);
            Assert.DoesNotContain(":", notice.Text);
        }
    }
}
