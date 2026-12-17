using System.Text.Json;

namespace AgentBridge.Relay;

public sealed partial class RelayMessageQueue
{
    // Shorter than delivered-to-host, so existing retirement-byte reservations cover expiry.
    const string FailedExpired = "failed:expired";
    const string ExpiredRetention = "expired-retention";
    readonly TimeSpan? ttl = ValidateTtl(messageTtl);
    readonly TimeSpan? retention = receiptRetention is { } duration && duration <= TimeSpan.Zero
        ? throw new ArgumentOutOfRangeException(nameof(receiptRetention)) : receiptRetention;

    // An elapsed receipt's tombstone, once its request is this old, is deleted: the id is free again. Only with a retention, since
    // nothing becomes a tombstone without one.
    readonly TimeSpan? bindingLifetime = requestBindingLifetime switch
    {
        null => null,
        { } d when d <= TimeSpan.Zero => throw new ArgumentOutOfRangeException(nameof(requestBindingLifetime)),
        { } d when receiptRetention is null => throw new ArgumentException("A request binding lifetime needs a receipt retention.", nameof(requestBindingLifetime)),
        { } d => d,
    };

    static TimeSpan? ValidateTtl(TimeSpan? value) => value is { } duration && duration <= TimeSpan.Zero
        ? throw new ArgumentOutOfRangeException(nameof(messageTtl))
        : value;

    static Receipt ReceiptFor(Entry entry) => (entry.State.StartsWith(Failed, StringComparison.Ordinal)
        ? new Receipt(entry.Request, "failed", entry.State[Failed.Length..]) : new Receipt(entry.Request, entry.State))
        with { Uncertain = entry.Uncertain == true, Late = entry.Late };

    bool IsExpired(DateTimeOffset acceptedAt, DateTimeOffset now) =>
        ttl is { } duration && now - acceptedAt >= duration;

    async Task<(StoredRoster? Stored, Document Document)> ReadAsync(string name, string account, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var snapshot = await ReadDocumentAsync(name, account, ct);
            if (ttl is null && retention is null && bindingLifetime is null) { return snapshot; }
            var now = clock.GetUtcNow();
            var changed = false;
            for (var i = 0; i < snapshot.Document.Entries.Count; i++)
            {
                var entry = snapshot.Document.Entries[i];
                if (entry.State == Queued && IsExpired(entry.AcceptedAt, now))
                { snapshot.Document.Entries[i] = entry with { Capsule = null, State = FailedExpired, TerminalAt = now }; }
                // Retention runs from the latest committed transition: the host ack or expiry, or a later session outcome (O3).
                else if (retention is { } keep && entry.TerminalAt is { } ended && now - Max(ended, entry.OutcomeAt) >= keep)
                {
                    snapshot.Document.Entries[i] = entry with
                    { State = ExpiredRetention, TerminalAt = null, Uncertain = null, OutcomeAt = null, Late = null };
                }
                else { continue; }
                changed = true;
            }
            // Its receipt already elapsed: the binding goes too, freeing its entry and its bytes (#7847).
            if (bindingLifetime is { } life && snapshot.Document.Entries.RemoveAll(e => e.State == ExpiredRetention && now - e.AcceptedAt >= life) > 0)
            { changed = true; }
            if (!changed) { return snapshot; }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot.Document);
            if (bytes.Length > MaxDocumentBytes) { throw new InvalidDataException(); }
            var etag = await store.WriteAsync(name, bytes, snapshot.Stored?.ETag, ct);
            if (etag is not null) { return (new(bytes, etag), snapshot.Document); }
        }
        throw new RelayQueueException("unavailable");
    }
}
