namespace AgentBridge.Relay;

// S9 (#5578): the target host's session outcome for a request in its own mailbox, per O3 as Engineering ruled it
// (docs/design/relay-store-and-forward-slices.md). Every transition is monotonic under the account document's CAS:
// a terminal state never changes, uncertainty is sticky history, and only the host's proof that nothing could have
// been sent fails an accepted request. A repeated report is answered from the stored entry and writes nothing.
public sealed partial class RelayMessageQueue
{
    public const string DeliveredToSession = "delivered-to-session";
    const string Failed = "failed:", FailedTargetEnded = "failed:target-ended", FailedRefused = "failed:refused";
    const int OutcomeVersion = 4;
    // The most one entry's outcome adds: ,"Uncertain":true (17), ,"OutcomeAt":"<33-char round-trip time>" (47) and a
    // longer state (3), or ,"Late":"uncertain" (18) and the time on an expired entry.
    public const int OutcomeReserve = 72;

    // The host argument must be the reporting socket's authenticated device, as for AcknowledgeAsync.
    public Task<Receipt> OutcomeAsync(string account, string host, Guid request, string session, string outcome, string? reason,
        CancellationToken ct = default)
    {
        var failed = (outcome, reason) switch
        {
            ("delivered" or "uncertain", null) => null,
            ("failed", "target-ended") => FailedTargetEnded,
            ("failed", "refused") => FailedRefused,
            _ => throw new ArgumentException("Invalid relay message outcome.", nameof(outcome)),
        };
        return ChangeAsync(account, host, entries =>
        {
            var index = entries.FindIndex(e => e.TargetHost == host.ToLowerInvariant() && e.Request == request);
            if (index < 0) { throw new RelayQueueException("not-found"); }
            var entry = entries[index];
            if (entry.Session != session) { throw new RelayQueueException("request-conflict"); }
            var now = clock.GetUtcNow();
            // A lost ack never blocks reporting: the bound outcome takes host custody in the same write, so nothing is reoffered.
            var custody = entry.State == Queued;
            if (custody) { entry = entry with { Capsule = null, State = DeliveredToHost, TerminalAt = now }; }
            var next = Apply(entry, outcome, failed, now) ?? (custody ? entry : null);
            if (next is null) { return (ReceiptFor(entry), false); }
            entries[index] = next;
            return (ReceiptFor(next), true);
        }, ct);
    }

    // Null when the report changes nothing (a repeat, or an entry past the point it could move).
    static Entry? Apply(Entry entry, string outcome, string? failed, DateTimeOffset now) => entry.State switch
    {
        DeliveredToHost => outcome switch
        {
            "delivered" => entry with { State = DeliveredToSession, OutcomeAt = now },
            "uncertain" => entry.Uncertain == true ? null : entry with { Uncertain = true, OutcomeAt = now },
            // Possibly typed: never offered as safe to resend.
            _ => entry.Uncertain == true ? throw Regression() : entry with { State = failed!, OutcomeAt = now },
        },
        DeliveredToSession => outcome == "failed" ? throw Regression() : null,
        FailedTargetEnded or FailedRefused => entry.State == failed ? null : throw Regression(),
        // Expiry records a missing committed ack, not that nothing was written: a late outcome is kept beside the failure.
        FailedExpired => outcome switch
        {
            "delivered" => entry.Late == "delivered" ? null : entry with { Late = "delivered", OutcomeAt = now },
            "uncertain" => entry.Late is not null ? null : entry with { Late = "uncertain", OutcomeAt = now },
            _ => null,
        },
        _ => null,
    };

    static RelayQueueException Regression() => new("state-regression");

    // Each relay answer carrying a receipt adds these only when set, so earlier readers see today's frames unchanged.
    internal static void AddOutcome(Dictionary<string, object?> result, Receipt? receipt)
    {
        if (receipt?.Uncertain == true) { result["uncertain"] = true; }
        if (receipt?.Late is { } late) { result["late"] = late; }
    }

    static DateTimeOffset Max(DateTimeOffset at, DateTimeOffset? later) => later is { } outcome && outcome > at ? outcome : at;

    // Uncertain only on host custody, late only on expiry, and an outcome time exactly when an outcome was recorded.
    static bool ValidOutcome(Entry e) =>
        (e.Uncertain is null || e.Uncertain == true && e.State is DeliveredToHost or DeliveredToSession) &&
        (e.Late is null || e.Late is "delivered" or "uncertain" && e.State == FailedExpired) &&
        (e.OutcomeAt is not null) == (e.Uncertain == true || e.Late is not null || e.State is DeliveredToSession or FailedTargetEnded or FailedRefused);
}
