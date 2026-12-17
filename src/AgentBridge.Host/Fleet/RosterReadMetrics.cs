using System.Globalization;

namespace AgentBridge.Host.Fleet;

internal enum RosterReadMiss
{
    Truncated, Stale, RelayReadFailed, Timeout, Disconnected, Unavailable,
    AccountChanged, ConnectionChanged, PublicationPending, MembershipChanged, InvalidRecord, Canceled,
}

internal sealed class RosterReadMetrics(Action<string> log, TimeProvider? clock = null)
{
    internal const decimal Target = 99.999m;
    readonly Action<string> write = log;
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly object gate = new();
    long reads, misses;
    // RosterStats: misses by fixed cause code and the latency of reads that succeeded.
    readonly Dictionary<string, long> byCause = new(StringComparer.Ordinal);
    readonly RosterStats.Samples latency = new();
    internal sealed record Details(long Reads, long Misses, IReadOnlyDictionary<string, long> ByCause, long? P50Ms, long? P95Ms);
    internal Details Detail { get { lock (gate) { return new(reads, misses, new Dictionary<string, long>(byCause), latency.Percentile(50), latency.Percentile(95)); } } }
    internal sealed record Counts(long Reads, long Misses)
    {
        internal decimal? Availability => Reads == 0 ? null : 100m * (Reads - Misses) / Reads;
        internal decimal Budget => ErrorBudget(Reads);
        internal bool WithinBudget => Reads != 0 && FitsBudget(Reads, Misses);
    }
    internal Counts Snapshot { get { lock (gate) { return new(reads, misses); } } }
    internal static decimal ErrorBudget(long reads) => reads * (1m - Target / 100m);
    internal static bool FitsBudget(long reads, long misses) => misses <= ErrorBudget(reads);
    internal static string Code(RosterReadMiss cause) => cause switch
    {
        RosterReadMiss.Truncated => "truncated", RosterReadMiss.Stale => "stale",
        RosterReadMiss.RelayReadFailed => "relay_read_failed", RosterReadMiss.Timeout => "timeout",
        RosterReadMiss.Disconnected => "disconnected", RosterReadMiss.Unavailable => "unavailable",
        RosterReadMiss.AccountChanged => "account_changed", RosterReadMiss.ConnectionChanged => "connection_changed",
        RosterReadMiss.PublicationPending => "publication_pending", RosterReadMiss.MembershipChanged => "membership_changed",
        RosterReadMiss.InvalidRecord => "invalid_record", RosterReadMiss.Canceled => "canceled",
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };
    internal Attempt Begin() { lock (gate) { return new(this, ++reads, time.GetTimestamp()); } }
    internal void Record(RosterReadMiss? cause)
    {
        var attempt = Begin();
        if (cause is { } miss) { attempt.Fail(miss); }
    }

    // The completion fence can reject a previously returned snapshot. Charge that read,
    // not a second read, and never charge repeated completion failures twice.
    internal sealed class Attempt(RosterReadMetrics owner, long read, long started = 0)
    {
        bool failed, timed;

        // The read returned a snapshot: its latency counts once (a completion fence may still fail it later).
        internal void Succeed()
        {
            lock (owner.gate)
            {
                if (failed || timed) { return; }
                timed = true;
                owner.latency.Add(owner.time.GetElapsedTime(started));
            }
        }

        internal void Fail(RosterReadMiss cause)
        {
            var code = Code(cause);
            lock (owner.gate)
            {
                if (failed) { return; }
                failed = true;
                owner.misses++;
                owner.byCause[code] = owner.byCause.GetValueOrDefault(code) + 1;
            }
            owner.write(string.Create(CultureInfo.InvariantCulture, $"roster read miss read={read} cause={code}"));
        }
    }
}
