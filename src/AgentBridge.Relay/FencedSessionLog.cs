using System.Collections.Immutable;
using System.Text.Json;

namespace AgentBridge.Relay;

// Dark storage core, not an ingress or an authorization boundary. Future handlers must
// authenticate the partition and validate the event allow-list/signatures before calling it.
internal sealed class FencedSessionLog
{
    internal readonly record struct Partition(string Residency, string Account, string Machine);
    internal readonly record struct Scope(long Membership, Guid Incarnation);
    internal enum EventClass { Lifecycle, Field }
    internal sealed record Operation(Scope Producer, EventClass Class, long Sequence, string OperationId,
        string Session, string Generation, string Content, int SchemaVersion = 1);
    internal sealed record Result(string Code, long? Offset = null);
    internal sealed record CommittedEntry(long Offset, DateTimeOffset At, Operation Operation);
    internal sealed record Cursor(long HighWater, long RejectedThrough, ImmutableArray<CommittedEntry> Results);
    internal sealed record PartitionState(long Fence, Scope Producer, long Offset, Cursor Lifecycle, Cursor Field);
    internal sealed record Transition(PartitionState State, CommittedEntry? Entry, Result Result);

    readonly ISessionLogStore store;
    readonly int countLimit, byteLimit, retirementLimit;

    internal FencedSessionLog(ISessionLogStore store, int resultsPerPool = 2048,
        int bytesPerPool = 2 * 1024 * 1024, int retirementsPerTransaction = 64)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (resultsPerPool is < 1 or > 2048) { throw new ArgumentOutOfRangeException(nameof(resultsPerPool)); }
        if (bytesPerPool is < 1 or > 2 * 1024 * 1024) { throw new ArgumentOutOfRangeException(nameof(bytesPerPool)); }
        if (retirementsPerTransaction is < 1 or > 4096) { throw new ArgumentOutOfRangeException(nameof(retirementsPerTransaction)); }
        this.store = store;
        countLimit = resultsPerPool;
        byteLimit = bytesPerPool;
        retirementLimit = retirementsPerTransaction;
    }

    internal static string Id(Scope producer, EventClass kind, long sequence) =>
        FormattableString.Invariant($"{producer.Membership}:{producer.Incarnation:N}:{(int)kind}:{sequence}");

    // Charge a conservative serialized result, including the widest offset and timestamp.
    internal static int Size(Operation operation) =>
        JsonSerializer.SerializeToUtf8Bytes(new CommittedEntry(long.MaxValue, DateTimeOffset.MaxValue, operation)).Length;

    internal async ValueTask<Result> AppendAsync(Partition partition, long fence, Operation operation,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!Text(partition.Residency, 128) || !Text(partition.Account, 128) || !Wire.IsDeviceId(partition.Machine)
            || partition.Machine != partition.Machine.ToLowerInvariant())
        { return new("invalid-partition"); }
        if (fence < 1 || !Valid(operation)) { return new("invalid-operation"); }
        try { return await store.TransactAsync(partition, (state, now) => Append(state, now, fence, operation), ct); }
        catch (OperationCanceledException) { return new("unknown"); }
        catch (TimeoutException) { return new("unknown"); }
    }

    Transition Append(PartitionState state, DateTimeOffset now, long fence, Operation operation)
    {
        Transition Reply(PartitionState next, string code, long? offset = null) => new(next, null, new(code, offset));
        if (state.Fence != fence) { return Reply(state, "stale-fence"); }
        if (state.Producer != operation.Producer) { return Reply(state, "stale-publisher"); }
        if (state.Offset < 0 || !ValidCursor(state.Lifecycle, state, EventClass.Lifecycle, now)
            || !ValidCursor(state.Field, state, EventClass.Field, now))
        { return Reply(state, "unavailable"); }
        var budget = retirementLimit;
        var lifecycle = Trim(state.Lifecycle, now, 0, 0, ref budget, out var lifecyclePending);
        var field = Trim(state.Field, now, 0, 0, ref budget, out var fieldPending);
        if (lifecycle is null || field is null) { return Reply(state, "unavailable"); }
        var next = state with { Lifecycle = lifecycle, Field = field };
        var cursor = operation.Class == EventClass.Lifecycle ? lifecycle : field;
        if (operation.Sequence <= cursor.RejectedThrough) { return Reply(next, "retry-expired"); }
        if (lifecyclePending || fieldPending) { return Reply(next, "pending"); }
        var prior = cursor.Results.FirstOrDefault(e => e.Operation.Sequence == operation.Sequence);
        if (prior is not null)
        {
            return prior.Operation == operation ? Reply(next, "committed", prior.Offset) : Reply(next, "operation-conflict");
        }
        if (operation.Sequence <= cursor.HighWater) { return Reply(next, "unknown"); }
        if (cursor.HighWater == long.MaxValue || operation.Sequence != cursor.HighWater + 1)
        { return Reply(next, "sequence-gap"); }
        var size = Size(operation);
        if (size > byteLimit || size > RosterFields.MaxRecordBytes || state.Offset == long.MaxValue)
        { return Reply(next, "capacity"); }
        cursor = Trim(cursor, now, 1, size, ref budget, out var pending);
        if (cursor is null) { return Reply(state, "unavailable"); }
        if (pending)
        {
            next = operation.Class == EventClass.Lifecycle ? next with { Lifecycle = cursor } : next with { Field = cursor };
            return Reply(next, "pending");
        }
        var entry = new CommittedEntry(state.Offset + 1, now, operation);
        cursor = cursor with { HighWater = operation.Sequence, Results = cursor.Results.Add(entry) };
        next = operation.Class == EventClass.Lifecycle
            ? next with { Offset = entry.Offset, Lifecycle = cursor }
            : next with { Offset = entry.Offset, Field = cursor };
        return new(next, entry, new("committed", entry.Offset));
    }

    Cursor? Trim(Cursor cursor, DateTimeOffset now, int incoming, int bytes, ref int budget, out bool pending)
    {
        pending = false;
        var results = cursor.Results;
        var retainedBytes = results.Sum(e => Size(e.Operation));
        var removed = 0;
        var floor = cursor.RejectedThrough;
        while (removed < results.Length && (now - results[removed].At >= TimeSpan.FromHours(24)
            || results.Length - removed + incoming > countLimit || retainedBytes + bytes > byteLimit))
        {
            if (budget == 0) { pending = true; break; }
            var oldest = results[removed];
            // Missing mappings are unknown, not permission to retire an unproved prefix.
            if (oldest.Operation.Sequence != floor + 1) { return null; }
            floor = oldest.Operation.Sequence;
            retainedBytes -= Size(oldest.Operation);
            removed++;
            budget--;
        }
        return cursor with { RejectedThrough = floor, Results = results.RemoveRange(0, removed) };
    }

    static bool ValidCursor(Cursor cursor, PartitionState state, EventClass kind, DateTimeOffset now)
    {
        if (cursor is null || cursor.RejectedThrough < 0 || cursor.HighWater < cursor.RejectedThrough
            || cursor.Results.IsDefault || cursor.Results.Length > 2048) { return false; }
        long sequence = cursor.RejectedThrough, offset = 0, bytes = 0;
        foreach (var result in cursor.Results)
        {
            if (result is null || !Valid(result.Operation) || result.Operation.Producer != state.Producer
                || result.Operation.Class != kind || result.Operation.Sequence <= sequence
                || result.Operation.Sequence > cursor.HighWater || result.Offset <= offset
                || result.Offset > state.Offset || result.At > now) { return false; }
            sequence = result.Operation.Sequence;
            offset = result.Offset;
            bytes += Size(result.Operation);
        }
        return bytes <= 2 * 1024 * 1024;
    }

    internal static bool Valid(Operation operation) => operation is not null && operation.SchemaVersion == 1
        && operation.Producer.Membership > 0 && operation.Producer.Incarnation != Guid.Empty
        && Enum.IsDefined(operation.Class) && operation.Sequence > 0
        && operation.OperationId == Id(operation.Producer, operation.Class, operation.Sequence)
        && Text(operation.Session, 128) && Text(operation.Generation, 128)
        && Text(operation.Content, RosterFields.MaxRecordBytes);

    static bool Text(string value, int max) => value is { Length: > 0 } && value.Length <= max;
}

// Execute a pure transition against current, partition-scoped state and authoritative store time.
// The adapter must linearize the read/fence check, append, result/cursor update and floor+deletion
// as ONE conditional, durably replicated transaction; retry CAS conflicts by reevaluating it.
// Return the transition's result only after commit, unknown on ambiguous commit, unavailable
// for missing/corrupt state. Never initialize missing cursors or fall back to process memory.
// Choose the core's retirement budget to fit the backend; persist only the atomic delta,
// not the whole callback snapshot. A pending result committed retirement only: retry the SAME
// operation. Cancellation/timeouts after submission are unknown. Other exceptions propagate;
// callers must also treat those as ambiguous, never as permission to mint another operation.
internal interface ISessionLogStore
{
    ValueTask<FencedSessionLog.Result> TransactAsync(FencedSessionLog.Partition partition,
        Func<FencedSessionLog.PartitionState, DateTimeOffset, FencedSessionLog.Transition> change, CancellationToken ct);
}
