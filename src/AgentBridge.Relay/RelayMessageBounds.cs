namespace AgentBridge.Relay;

public sealed record RelayMessageBounds(int? SenderCount = null, int? SenderBytes = null,
    int? TargetCount = null, int? TargetBytes = null, int? SenderSharePercent = null,
    int? AccountCount = null, int? AccountBytes = null);

public sealed partial class RelayMessageQueue
{
    readonly RelayMessageBounds? admissionBounds = ValidateBounds(bounds);

    static RelayMessageBounds? ValidateBounds(RelayMessageBounds? value)
    {
        if (value is null) { return null; }
        if (value.SenderCount is <= 0 || value.SenderBytes is <= 0 ||
            value.TargetCount is <= 0 || value.TargetBytes is <= 0 ||
            value.AccountCount is <= 0 || value.AccountBytes is <= 0 ||
            value.SenderSharePercent is <= 0 or >= 100)
        { throw new ArgumentOutOfRangeException(nameof(bounds)); }
        if (value.SenderSharePercent is not null && value.TargetCount is null && value.TargetBytes is null)
        { throw new ArgumentException("Sender share requires a target count or byte bound.", nameof(bounds)); }
        return value;
    }

    void CheckAccountBounds(List<Entry> entries, Offer offer)
    {
        if (admissionBounds is not { } limits) { return; }
        var queued = entries.Where(e => e.State == Queued).ToArray();
        if (queued.LongLength + 1 > (limits.AccountCount ?? long.MaxValue) ||
            queued.Sum(e => (long)e.Capsule!.Length) + offer.Capsule.Length > (limits.AccountBytes ?? long.MaxValue))
        { throw new RelayQueueException("account-bound"); }
    }

    void CheckAdmissionBounds(List<Entry> entries, Offer offer)
    {
        if (admissionBounds is not { } limits) { return; }
        var queued = entries.Where(e => e.State == Queued).ToArray();
        // Host-wide within this mailbox: changing principal or session cannot evade a sender quota.
        var sender = queued.Where(e => string.Equals(e.SenderHost, offer.SenderHost,
            StringComparison.OrdinalIgnoreCase)).ToArray();
        var size = offer.Capsule.Length;
        if (queued.Length + 1L > (limits.TargetCount ?? long.MaxValue) ||
            queued.Sum(e => (long)e.Capsule!.Length) + size > (limits.TargetBytes ?? long.MaxValue) ||
            sender.Length + 1L > SenderLimit(limits.SenderCount, limits.TargetCount, limits.SenderSharePercent) ||
            sender.Sum(e => (long)e.Capsule!.Length) + size >
                SenderLimit(limits.SenderBytes, limits.TargetBytes, limits.SenderSharePercent))
        { throw new RelayQueueException("queue-bound"); }
    }

    static long SenderLimit(int? sender, int? target, int? share) =>
        Math.Min(sender ?? long.MaxValue, target is { } cap && share is { } percent
            ? (long)cap * percent / 100 : long.MaxValue);
}
