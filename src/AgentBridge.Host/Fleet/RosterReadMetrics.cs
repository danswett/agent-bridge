using System.Globalization;

namespace AgentBridge.Host.Fleet;

internal enum RosterReadMiss
{
    Truncated, Stale, RelayReadFailed, Timeout, Disconnected, Unavailable,
    AccountChanged, ConnectionChanged, PublicationPending, MembershipChanged, InvalidRecord, Canceled,
}

internal sealed class RosterReadMetrics(Action<string> log)
{
    internal const decimal Target = 99.999m;
    readonly Action<string> write = log;
    readonly object gate = new();
    long reads, misses;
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
    internal Attempt Begin() { lock (gate) { return new(this, ++reads); } }
    internal void Record(RosterReadMiss? cause)
    {
        var attempt = Begin();
        if (cause is { } miss) { attempt.Fail(miss); }
    }

    // The completion fence can reject a previously returned snapshot. Charge that read,
    // not a second read, and never charge repeated completion failures twice.
    internal sealed class Attempt(RosterReadMetrics owner, long read)
    {
        bool failed;
        internal void Fail(RosterReadMiss cause)
        {
            var code = Code(cause);
            lock (owner.gate)
            {
                if (failed) { return; }
                failed = true;
                owner.misses++;
            }
            owner.write(string.Create(CultureInfo.InvariantCulture, $"roster read miss read={read} cause={code}"));
        }
    }
}
