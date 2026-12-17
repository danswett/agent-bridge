using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Data.Tables;

namespace AgentBridge.Relay;

// The account fence for Phase 1 role seats and custody (docs/design/roster-seats-phase1.md, accepted by Eng Dec 12 2026):
// one Table partition per account and one fence row `F` that every mutation rewrites with If-Match on the ETag it read first.
// So all seat and custody changes in an account are totally ordered across relay replicas, with no in-process lock: capture
// F (with the store's own time), decide from the rows, commit the decision together with F, and on a lost race re-read and
// re-decide once, else `busy`. The seat and custody rules sit on top of this seam. Not registered or provisioned: dark.
internal sealed class RoleSeatFence(ISessionLogTable table, byte[] partitionKey)
{
    internal const string FenceRow = "F";

    // Refuse any decision that writes rows while this fence's own F says killed: set for the review-record table, whose kill state is
    // the seat fence's, mirrored onto F (MirrorAuthorityAsync). The seat store leaves it off and decides kills itself.
    internal bool RefuseKilled { get; init; }

    // F at the time of the read: its generation, kill state, the highest kill epoch applied from each host device (kill epochs
    // are host-local, so they are compared only within one host), ETag (null before the first write) and SeenAt, the latest store
    // time any committed transaction decided at. Time never runs backwards past it, so a lease seen expired by a committed
    // decision stays expired even if a later store response carries an earlier time.
    // AuthorityVersion counts every kill, unkill and host revocation (seat fence), so a mirror of it on another table (review records)
    // takes only newer states, never goes back to an older one, and invalidates every write that read the older F.
    internal sealed record Fence(long Generation, bool Killed, ImmutableSortedDictionary<string, long> KillEpochs, ETag? ETag, DateTimeOffset SeenAt = default,
        long AuthorityVersion = 0);

    // What a decision reads: the fence, the store's time for leases, and the rows under the prefixes it asked for.
    internal sealed record Snapshot(Fence Fence, DateTimeOffset Now, IReadOnlyDictionary<string, TableEntity> Rows);

    // Rows to write (each with the ETag it was read at, or Add when new), an optional new fence, and the caller's result.
    // No writes means a read-only answer, committed nothing.
    internal sealed record Decision<T>(T Result, IReadOnlyList<TableTransactionAction> Writes, Fence? NextFence = null);

    internal enum Status { Committed, ReadOnly, Busy, Unavailable, Unknown, NotAllowed }

    // The partition is an HMAC of the account, never the account itself (as TableSessionLogStore).
    internal string Partition(string account) =>
        Convert.ToHexString(HMACSHA256.HashData(partitionKey, Encoding.UTF8.GetBytes(account)));

    // admitted, when given, is asked after F is captured and before each decision, the retry included (roster-seats-phase1.md:
    // capture F, verify admission, decide and commit; repeat both after a conflict). A refusal commits nothing.
    internal async Task<(Status Status, T? Result)> RunAsync<T>(string account, IReadOnlyList<string> prefixes,
        Func<Snapshot, Decision<T>> decide, CancellationToken ct = default, Func<CancellationToken, Task<bool>>? admitted = null)
    {
        var partition = Partition(account);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            Snapshot snapshot;
            try { snapshot = await ReadAsync(partition, prefixes, ct); }
            catch (Exception e) when (Outage(e, ct)) { return (Status.Unavailable, default); }
            if (admitted is not null && !await admitted(ct)) { return (Status.NotAllowed, default); }
            var decision = decide(snapshot);
            // This table's own kill state, read with F in this very attempt (RefuseKilled, review records): a kill mirrored here
            // commits on F, so a write that read F before it loses its CAS, re-reads and is refused. Reads and F-only commits stand.
            if (RefuseKilled && snapshot.Fence.Killed && decision.Writes.Count > 0) { return (Status.NotAllowed, default); }
            if (decision.Writes.Count == 0 && decision.NextFence is null)
            {
                // A read-only answer stands only as one view: F unchanged after every row (every page) was read, so no mutation
                // committed in between. Absence in it is then evidence (a no-match); else decide again, once, then busy.
                try { if ((await table.GetAsync(partition, FenceRow, ct)).Row?.ETag == snapshot.Fence.ETag) { return (Status.ReadOnly, decision.Result); } }
                catch (Exception e) when (Outage(e, ct)) { return (Status.Unavailable, default); }
                continue;
            }
            var fence = (decision.NextFence ?? snapshot.Fence) with { SeenAt = snapshot.Now };
            var row = FenceEntity(partition, fence);
            TableTransactionAction fenceWrite = snapshot.Fence.ETag is { } etag
                ? new(TableTransactionActionType.UpdateReplace, row, etag) : new(TableTransactionActionType.Add, row);
            try
            {
                await table.SubmitAsync([fenceWrite, .. decision.Writes.Select(w => Bind(partition, w))], ct);
                return (Status.Committed, decision.Result);
            }
            // Another mutation committed first: re-read and decide again, once.
            catch (RequestFailedException e) when (e.Status is 409 or 412) { }
            catch (RequestFailedException e) when (e.Status is 400 or 404) { return (Status.Unavailable, default); }
            // The write may or may not have applied: the caller must re-read before acting on it.
            catch (Exception e) when (Outage(e, ct)) { return (Status.Unknown, default); }
        }
        return (Status.Busy, default);
    }

    // The account kill on this table's fence, for another store's writes to honour (review records): unreadable is killed.
    internal async Task<bool> KilledAsync(string account, CancellationToken ct)
    {
        try { return (await table.GetAsync(Partition(account), FenceRow, ct)).Row?.GetBoolean("killed") ?? false; }
        catch (Exception e) when (Outage(e, ct)) { return true; }
    }

    // This table's kill state and authority version as F holds them; null when F cannot be read (the caller fails closed).
    internal async Task<(bool Killed, long Version)?> AuthorityStateAsync(string account, CancellationToken ct)
    {
        try
        {
            var f = (await table.GetAsync(Partition(account), FenceRow, ct)).Row;
            return f is null ? (false, 0) : (f.GetBoolean("killed") ?? false, f.GetInt64("authorityVersion") ?? 0);
        }
        catch (Exception e) when (Outage(e, ct)) { return null; }
    }

    // Mirrors another fence's kill state and authority version onto this one, on F: only a newer version is taken, so mirrors that cross
    // settle on the latest state. Committed or ReadOnly (already as new) is success.
    internal async Task<bool> MirrorAuthorityAsync(string account, bool killed, long version, CancellationToken ct)
    {
        var (status, _) = await RunAsync(account, [], s => version > s.Fence.AuthorityVersion
            ? new Decision<bool>(true, [], s.Fence with { Generation = s.Fence.Generation + 1, Killed = killed, AuthorityVersion = version })
            : new Decision<bool>(true, []), ct);
        return status is Status.Committed or Status.ReadOnly;
    }

    // A store failure or timeout, including Azure.Core's network timeout, which surfaces as an OperationCanceledException the caller
    // did not ask for (Eng, Dec 14; found by NATIVE R6). Before any write it answers unavailable; once the transaction may have been
    // sent, unknown, never unavailable. The caller's own cancellation still propagates.
    internal static bool Outage(Exception e, CancellationToken ct) =>
        e is RequestFailedException or TimeoutException || e is OperationCanceledException && !ct.IsCancellationRequested;

    async Task<Snapshot> ReadAsync(string partition, IReadOnlyList<string> prefixes, CancellationToken ct)
    {
        // F first, with the store's own time; every row the decision writes is then bound to its own ETag as well.
        var (f, now) = await table.GetAsync(partition, FenceRow, ct);
        var fence = f is null ? new Fence(0, false, NoKills, null)
            : new Fence(f.GetInt64("generation") ?? 0, f.GetBoolean("killed") ?? false, KillEpochs(f), f.ETag,
                f.GetDateTimeOffset("seenAt") ?? default, f.GetInt64("authorityVersion") ?? 0);
        var rows = new Dictionary<string, TableEntity>(StringComparer.Ordinal);
        foreach (var prefix in prefixes)
        {
            foreach (var row in await table.QueryAsync(partition, prefix, ct)) { rows[row.RowKey] = row; }
        }
        return new(fence, now > fence.SeenAt ? now : fence.SeenAt, rows);
    }

    static TableEntity FenceEntity(string partition, Fence fence) => new(partition, FenceRow)
    {
        ["generation"] = fence.Generation, ["killed"] = fence.Killed, ["killEpochs"] = JsonSerializer.Serialize(fence.KillEpochs),
        ["seenAt"] = fence.SeenAt, ["authorityVersion"] = fence.AuthorityVersion,
    };

    static readonly ImmutableSortedDictionary<string, long> NoKills = ImmutableSortedDictionary.Create<string, long>(StringComparer.Ordinal);

    // Every fence write stores the map ("{}" before any kill). Kill state this relay cannot read is never taken as no kills: a
    // missing, wrong-typed, empty or malformed value, or a non-positive epoch, fails the read and the caller answers unavailable.
    static ImmutableSortedDictionary<string, long> KillEpochs(TableEntity f)
    {
        if (!f.TryGetValue("killEpochs", out var value) || value is not string { Length: > 0 } json) { throw Unreadable(); }
        try
        {
            if (JsonSerializer.Deserialize<Dictionary<string, long>>(json) is not { } map || map.Any(p => p.Key.Length == 0 || p.Value <= 0))
            { throw Unreadable(); }
            return map.ToImmutableSortedDictionary(StringComparer.Ordinal);
        }
        catch (JsonException) { throw Unreadable(); }
    }

    static RequestFailedException Unreadable() => new("Unreadable fence row.");

    // A decision names rows by RowKey only; the partition is always the account's.
    static TableTransactionAction Bind(string partition, TableTransactionAction write)
    {
        var entity = new TableEntity((TableEntity)write.Entity) { PartitionKey = partition };
        if (entity.RowKey == FenceRow) { throw new InvalidOperationException("a decision cannot write the fence row directly"); }
        return new(write.ActionType, entity, write.ETag);
    }
}
