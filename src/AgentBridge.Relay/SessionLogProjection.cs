using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using static AgentBridge.Relay.FencedSessionLog;

namespace AgentBridge.Relay;

// Dark, last-known projection only. Ingress must authenticate/validate events before append;
// the future checkpoint adapter must bind the digest to trusted, committed store metadata.
// Admission must reserve update/end headroom and Preview inside the SAME fenced append
// transaction. A refusal after commit holds an incomplete stream; never skip that entry.
internal sealed class SessionLogProjection
{
    internal sealed record Change(string Kind, DateTimeOffset ObservedAt,
        ImmutableDictionary<string, string> Fields, string? TerminalEvidence = null);
    internal sealed record Field(string Value, DateTimeOffset ObservedAt, long Offset);
    internal sealed record Row(string Session, string Generation,
        ImmutableDictionary<string, Field> Fields, CommittedEntry? End = null);
    internal sealed record Snapshot(int Version, Partition Partition, Scope Producer, long Offset,
        long LifecycleHighWater, long FieldHighWater, long LifecycleRejectedThrough,
        long FieldRejectedThrough, ImmutableArray<Row> Rows);
    internal sealed record Checkpoint(byte[] Bytes, string Sha256);

    static readonly JsonSerializerOptions Json = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 16 };
    readonly Func<Partition, Operation, bool> verifyEnd;
    readonly int maxRows, maxBytes;
    internal Snapshot Current { get; private set; }

    internal SessionLogProjection(Partition partition, Scope producer,
        Func<Partition, Operation, bool> verifyEnd, int maxRows = 4096, int maxBytes = 4 * 1024 * 1024)
    {
        ArgumentNullException.ThrowIfNull(verifyEnd);
        if (!Text(partition.Residency, 128) || !Text(partition.Account, 128)
            || !Wire.IsDeviceId(partition.Machine) || partition.Machine != partition.Machine.ToLowerInvariant()
            || producer.Membership < 1 || producer.Incarnation == Guid.Empty)
        { throw new ArgumentException("A bound partition and publisher are required."); }
        if (maxRows is < 1 or > 4096 || maxBytes is < 1 or > 4 * 1024 * 1024)
        { throw new ArgumentOutOfRangeException(nameof(maxRows), "Projection budgets exceed supported bounds."); }
        this.verifyEnd = verifyEnd;
        this.maxRows = maxRows;
        this.maxBytes = maxBytes;
        Current = new(1, partition, producer, 0, 0, 0, 0, 0, []);
    }

    internal Result Apply(Partition partition, CommittedEntry entry)
    {
        if (partition != Current.Partition || entry is null || !Valid(entry.Operation)
            || entry.Operation.Producer != Current.Producer || Size(entry.Operation) > RosterFields.MaxRecordBytes
            || entry.At < DateTimeOffset.UnixEpoch)
        { return new("invalid-entry"); }
        var operation = entry.Operation;
        var highWater = operation.Class == EventClass.Lifecycle ? Current.LifecycleHighWater : Current.FieldHighWater;
        if (Current.Offset == long.MaxValue || entry.Offset != Current.Offset + 1
            || highWater == long.MaxValue || operation.Sequence != highWater + 1)
        { return new("sequence-gap"); }
        var change = Read(entry);
        if (change is null) { return new("invalid-event"); }
        var index = -1;
        for (var i = 0; i < Current.Rows.Length; i++)
        {
            if (Current.Rows[i].Session == operation.Session && Current.Rows[i].Generation == operation.Generation)
            { index = i; break; }
        }
        if (index < 0 && change.Kind != "start") { return new("missing-session"); }
        if (change.Kind == "end" && !verifyEnd(partition, operation)) { return new("unverified-end"); }
        var row = index < 0 ? new Row(operation.Session, operation.Generation, ImmutableDictionary<string, Field>.Empty) : Current.Rows[index];
        if (row.End is null)
        {
            row = change.Kind == "end" ? row with { End = entry } : row with
            { Fields = row.Fields.SetItems(change.Fields.Select(f => KeyValuePair.Create(f.Key, new Field(f.Value, change.ObservedAt, entry.Offset)))) };
        }
        var next = Current with { Offset = entry.Offset,
            LifecycleHighWater = operation.Class == EventClass.Lifecycle ? operation.Sequence : Current.LifecycleHighWater,
            FieldHighWater = operation.Class == EventClass.Field ? operation.Sequence : Current.FieldHighWater,
            Rows = index < 0 ? Current.Rows.Add(row) : Current.Rows.SetItem(index, row) };
        if (row.Fields.Count > 64 || !Fits(next))
        { return new("capacity"); }
        Current = next;
        return new("applied", entry.Offset);
    }

    internal Result Preview(Partition partition, CommittedEntry entry) =>
        new SessionLogProjection(Current.Partition, Current.Producer, verifyEnd, maxRows, maxBytes)
        { Current = Current }.Apply(partition, entry);

    internal Checkpoint Capture(PartitionState committed)
    {
        if (committed is null || committed.Fence < 1 || committed.Producer != Current.Producer
            || committed.Offset != Current.Offset || committed.Lifecycle is null || committed.Field is null
            || committed.Lifecycle.HighWater != Current.LifecycleHighWater || committed.Field.HighWater != Current.FieldHighWater
            || committed.Lifecycle.RejectedThrough < Current.LifecycleRejectedThrough
            || committed.Field.RejectedThrough < Current.FieldRejectedThrough)
        { throw new InvalidOperationException("Checkpoint must cover exactly the committed projection."); }
        var snapshot = Current with { LifecycleRejectedThrough = committed.Lifecycle.RejectedThrough,
            FieldRejectedThrough = committed.Field.RejectedThrough };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        if (!ValidSnapshot(snapshot) || bytes.Length > maxBytes)
        { throw new InvalidOperationException("Invalid checkpoint or projection capacity exceeded."); }
        Current = snapshot;
        return new(bytes, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    internal Result Restore(Checkpoint checkpoint)
    {
        if (Current.Offset != 0) { return new("already-started"); }
        if (checkpoint?.Bytes is not { Length: > 0 } || checkpoint.Bytes.Length > maxBytes)
        { return new("invalid-checkpoint"); }
        var bytes = checkpoint.Bytes.ToArray();
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), checkpoint.Sha256, StringComparison.Ordinal))
        { return new("invalid-checkpoint"); }
        Snapshot? snapshot;
        try { snapshot = JsonSerializer.Deserialize<Snapshot>(bytes, Json); }
        catch (JsonException) { return new("invalid-checkpoint"); }
        if (snapshot is null || !ValidSnapshot(snapshot)) { return new("invalid-checkpoint"); }
        Current = snapshot;
        return new("restored", snapshot.Offset);
    }

    bool ValidSnapshot(Snapshot snapshot)
    {
        if (snapshot.Version != 1 || snapshot.Partition != Current.Partition || snapshot.Producer != Current.Producer
            || snapshot.Offset < 0 || snapshot.LifecycleHighWater < 0 || snapshot.LifecycleHighWater > snapshot.Offset
            || snapshot.FieldHighWater != snapshot.Offset - snapshot.LifecycleHighWater
            || snapshot.LifecycleRejectedThrough < 0 || snapshot.LifecycleRejectedThrough > snapshot.LifecycleHighWater
            || snapshot.FieldRejectedThrough < 0 || snapshot.FieldRejectedThrough > snapshot.FieldHighWater
            || snapshot.Rows.IsDefault || snapshot.Rows.Length > maxRows
            || (snapshot.Offset == 0) != snapshot.Rows.IsEmpty) { return false; }
        var identities = new HashSet<(string, string)>();
        foreach (var row in snapshot.Rows)
        {
            if (row is null || !Text(row.Session, 128) || !Text(row.Generation, 128)
                || !identities.Add((row.Session, row.Generation)) || row.Fields is null || row.Fields.Count > 64
                || row.Fields.Any(f => !Text(f.Key, 128) || f.Value is null || f.Value.Value is null
                    || f.Value.Value.Length > 4096 || f.Value.Offset < 1 || f.Value.Offset > snapshot.Offset
                    || f.Value.ObservedAt < DateTimeOffset.UnixEpoch)) { return false; }
            if (row.End is { } end && (!Valid(end.Operation) || Size(end.Operation) > RosterFields.MaxRecordBytes
                || end.Operation.Producer != snapshot.Producer
                || end.Operation.Session != row.Session || end.Operation.Generation != row.Generation
                || end.Offset < 1 || end.Offset > snapshot.Offset || end.Operation.Sequence > snapshot.LifecycleHighWater
                || Read(end)?.Kind != "end" || !verifyEnd(snapshot.Partition, end.Operation)
                || row.Fields.Values.Any(f => f.Offset >= end.Offset))) { return false; }
        }
        return Fits(snapshot);
    }

    bool Fits(Snapshot snapshot) => snapshot.Rows.Length <= maxRows
        && JsonSerializer.SerializeToUtf8Bytes(snapshot with { LifecycleRejectedThrough = long.MaxValue,
            FieldRejectedThrough = long.MaxValue }).Length <= maxBytes;

    static Change? Read(CommittedEntry entry)
    {
        Change? change;
        try { change = JsonSerializer.Deserialize<Change>(entry.Operation.Content, Json); }
        catch (JsonException) { return null; }
        if (change is null || change.Fields is null || change.Fields.Count > 64
            || change.ObservedAt < DateTimeOffset.UnixEpoch || entry.At < DateTimeOffset.UnixEpoch
            || change.Fields.Any(f => !Text(f.Key, 128) || f.Value is null || f.Value.Length > 4096))
        { return null; }
        return change.Kind switch
        {
            "start" when entry.Operation.Class == EventClass.Lifecycle && change.TerminalEvidence is null => change,
            "fields" when entry.Operation.Class == EventClass.Field && change.TerminalEvidence is null => change,
            "end" when entry.Operation.Class == EventClass.Lifecycle && change.Fields.IsEmpty
                && Text(change.TerminalEvidence, RosterFields.MaxRecordBytes) => change,
            _ => null
        };
    }

    static bool Text(string? value, int max) => value is { Length: > 0 } && value.Length <= max;
}
