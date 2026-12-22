using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #737 S3: a producer's repeats are capped, so one busy producer cannot evict the others' records from the shared ring.
public sealed class RepeatCappedJournalTests
{
    [Fact]
    public void Repeats_are_capped_per_key_and_per_class_within_the_window_and_progress_never_crowds_out_a_failure()
    {
        var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-15T12:00:00Z"));
        var inner = new DiagnosticsJournal(time);
        var capped = new RepeatCappedJournal(inner, time);
        JournalEntry Refused(int reason) => JournalEvents.DeliveryRefused(JournalOutcome.Refused, DeliveryLaneCode.Typed, (DeliveryReasonCode)reason, null);
        JournalEntry Queued(int reason) => JournalEvents.DeliveryStage(JournalStageName.Queued, JournalOutcome.Ok, DeliveryLaneCode.Typed, (DeliveryReasonCode)reason, null);
        Assert.Equal(RepeatCappedJournal.Total, Enumerable.Range(0, 20).Count(i => capped.Record(Queued(i))));
        Assert.Equal([true, true, true, false], Enumerable.Range(0, 4).Select(_ => capped.Record(Refused(15))));
        Assert.Equal(RepeatCappedJournal.Total - 3, Enumerable.Range(1, 20).Count(i => capped.Record(Refused(i % 10 + 3))));
        Assert.Equal(2 * RepeatCappedJournal.Total, inner.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Count);
        time.Advance(RepeatCappedJournal.Window - TimeSpan.FromSeconds(1));
        Assert.False(capped.Record(Refused(4)));
        Assert.False(capped.Record(Queued(0)));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(capped.Record(Refused(15)));
        Assert.True(capped.Record(Queued(0)));
        Assert.Equal(2 * RepeatCappedJournal.Total + 2, capped.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Count);
    }
}