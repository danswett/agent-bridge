using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Core.Tests;

// #742: the host's crash records for the app's next launch: crashes only, recent, newest first, a few.
public sealed class HostCrashesTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    static JournalEntry At(long seq, DateTimeOffset at, JournalKind kind, JournalOutcome outcome) =>
        JournalContract.Fit(JournalContract.Draft(kind, outcome, version: "0.1.42",
            exception: outcome == JournalOutcome.Failed ? new JournalException("System.InvalidOperationException", []) : null) with { Seq = seq, AtUtc = at })!;

    [Fact]
    public void Only_recent_crashes_newest_first_and_at_most_three()
    {
        JournalEntry[] newestFirst =
        [
            At(9, Now.AddMinutes(1), JournalKind.UnhandledException, JournalOutcome.Failed),
            At(8, Now, JournalKind.HostStopped, JournalOutcome.Ok),
            At(7, Now.AddHours(-1), JournalKind.UnhandledException, JournalOutcome.Failed),
            At(6, Now.AddHours(-2), JournalKind.RelayClosed, JournalOutcome.Unavailable),
            At(5, Now.AddHours(-3), JournalKind.HostStopped, JournalOutcome.Failed),
            At(4, Now.AddDays(-1), JournalKind.UnhandledException, JournalOutcome.Failed),
            At(3, Now.AddDays(-2), JournalKind.UnhandledException, JournalOutcome.Failed),
            At(2, Now.AddDays(-8), JournalKind.UnhandledException, JournalOutcome.Failed),
        ];

        var records = HostCrashes.From(newestFirst, Now);

        Assert.Equal([7L, 5, 4], records.Select(r => r.GetProperty("seq").GetInt64()));
        Assert.All(records, r => Assert.True(JournalCodec.TryRead(System.Text.Encoding.UTF8.GetBytes(r.GetRawText()), out _)));
    }

    sealed class Stuck : IDiagnosticsJournal
    {
        public readonly ManualResetEventSlim Gate = new();
        public JournalEntry? Kept;
        public bool Record(JournalEntry draft) { Gate.Wait(); Kept = draft; return true; }
        public JournalSnapshot Read(int maxEntries, int maxBytes) => throw new NotSupportedException();
    }

    // The dying host never waits on a stuck journal past the bound; a free one keeps the crash, type only.
    [Fact]
    public void A_fatal_record_is_bounded_and_kept_when_the_journal_is_free()
    {
        var stuck = new Stuck();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(HostCrashes.RecordFatal(stuck, new InvalidOperationException("C:\\Users\\dana secret"), "0.1.42", TimeSpan.FromMilliseconds(200)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
        stuck.Gate.Set();

        var free = new Stuck();
        free.Gate.Set();
        Assert.True(HostCrashes.RecordFatal(free, new InvalidOperationException("C:\\Users\\dana secret"), "0.1.42"));
        Assert.Equal((JournalKind.UnhandledException, "System.InvalidOperationException"), (free.Kept!.Kind, free.Kept.Exception!.Type));
        Assert.DoesNotContain("dana", System.Text.Json.JsonSerializer.Serialize(free.Kept), StringComparison.Ordinal);
    }

    [Fact]
    public void Nothing_older_than_a_week()
    {
        Assert.Empty(HostCrashes.From([At(1, Now - HostCrashes.Within - TimeSpan.FromSeconds(1), JournalKind.UnhandledException, JournalOutcome.Failed)], Now));
        Assert.Single(HostCrashes.From([At(1, Now - HostCrashes.Within, JournalKind.UnhandledException, JournalOutcome.Failed)], Now));
    }

    // Eng m92: host.crashes reads the journal at most once per Every; a call inside that answers what the last read found.
    [Fact]
    public void The_journal_is_read_at_most_once_per_interval()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Now);
        var reads = 0;
        var answer = HostCrashes.Throttled(() => { reads++; return [System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>($"{reads}")]; }, clock);

        Assert.Equal(1, answer()[0].GetInt32());
        clock.Advance(HostCrashes.Every - TimeSpan.FromSeconds(1));
        Assert.Equal(1, answer()[0].GetInt32());
        Assert.Equal(1, reads);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(2, answer()[0].GetInt32());
        Assert.Equal(2, reads);
    }

    [Fact]
    public void A_hook_failure_is_a_crash_record_too() =>
        Assert.Equal("HookFailed", Assert.Single(HostCrashes.From([At(1, Now, JournalKind.HookFailed, JournalOutcome.Failed)], Now)).GetProperty("kind").GetString());
}