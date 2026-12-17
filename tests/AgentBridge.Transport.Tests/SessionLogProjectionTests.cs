using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Relay;
using Xunit;
using static AgentBridge.Relay.FencedSessionLog;
using static AgentBridge.Relay.SessionLogProjection;

namespace AgentBridge.Transport.Tests;

public class SessionLogProjectionTests
{
    static readonly Partition Key = new("region", "account", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa");
    static readonly Scope Publisher = new(1, Guid.Parse("11111111-1111-1111-1111-111111111111"));
    static readonly DateTimeOffset Observed = DateTimeOffset.UnixEpoch;
    static CommittedEntry Entry(long offset = 1, long sequence = 1, string kind = "start",
        string value = "idle", string session = "execution", string generation = "generation")
    {
        var type = kind == "fields" ? EventClass.Field : EventClass.Lifecycle;
        var fields = kind == "end" ? ImmutableDictionary<string, string>.Empty
            : ImmutableDictionary<string, string>.Empty.Add("state", value);
        var content = JsonSerializer.Serialize(new Change(kind, Observed, fields, kind == "end" ? "signed-proof" : null));
        return new(offset, Observed.AddMinutes(offset), new(Publisher, type, sequence,
            Id(Publisher, type, sequence), session, generation, content));
    }
    static SessionLogProjection Projection(bool signed = false, int rows = 4096, int bytes = 4 * 1024 * 1024) =>
        new(Key, Publisher, (partition, operation) => signed && partition == Key
            && operation.Session == "execution" && operation.Content.Contains("signed-proof", StringComparison.Ordinal), rows, bytes);
    static PartitionState Committed(SessionLogProjection projection, long lifecycleFloor = 0, long fieldFloor = 0) =>
        new(7, Publisher, projection.Current.Offset, new(projection.Current.LifecycleHighWater, lifecycleFloor, []),
            new(projection.Current.FieldHighWater, fieldFloor, []));
    static Checkpoint Save(Snapshot snapshot)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot);
        return new(bytes, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    [Fact]
    public void Total_cache_loss_recovers_offline_fields_without_renewing_observations()
    {
        var live = Projection();
        Assert.Equal("applied", live.Apply(Key, Entry()).Code);
        var update = Entry(2, kind: "fields", value: "busy");
        Assert.Equal("applied", live.Apply(Key, update).Code);
        var recovered = Projection();
        Assert.Equal("restored", recovered.Restore(live.Capture(Committed(live, 1, 1))).Code);
        var row = Assert.Single(recovered.Current.Rows);
        Assert.Equal(new Field("busy", Observed, 2), row.Fields["state"]);
        Assert.Null(row.End);
        Assert.Equal(1, recovered.Current.LifecycleRejectedThrough);
        Assert.Equal(1, recovered.Current.FieldRejectedThrough);
        Assert.Throws<InvalidOperationException>(() => recovered.Capture(Committed(recovered)));
        Assert.Equal("applied", recovered.Apply(Key, Entry(3, 2, kind: "fields", value: "idle")).Code);
        Assert.Equal(Observed, Assert.Single(recovered.Current.Rows).Fields["state"].ObservedAt);
    }

    [Fact]
    public void Finished_and_omissions_are_not_terminal_and_fields_merge_independently()
    {
        var projection = Projection();
        projection.Apply(Key, Entry());
        var finished = Entry(2, kind: "fields") with { Operation = Entry(2, kind: "fields").Operation with
        { Content = JsonSerializer.Serialize(new Change("fields", Observed, ImmutableDictionary<string, string>.Empty.Add("finished", "true"))) } };
        Assert.Equal("applied", projection.Apply(Key, finished).Code);
        Assert.Equal(2, Assert.Single(projection.Current.Rows).Fields.Count);
        Assert.Null(Assert.Single(projection.Current.Rows).End);
        Assert.Equal("invalid-event", projection.Apply(Key, Entry(3, 2, kind: "omitted")).Code);
        Assert.Equal(2, projection.Current.Offset);
    }

    [Fact]
    public void Only_verified_exact_execution_end_is_retained_and_late_fields_cannot_resurrect_it()
    {
        var projection = Projection(signed: true);
        projection.Apply(Key, Entry());
        var end = Entry(2, 2, kind: "end");
        Assert.Equal("applied", projection.Apply(Key, end).Code);
        Assert.Equal("applied", projection.Apply(Key, Entry(3, kind: "fields", value: "busy")).Code);
        var row = Assert.Single(projection.Current.Rows);
        Assert.Equal(end, row.End);
        Assert.Equal("idle", row.Fields["state"].Value);
        Assert.Equal("applied", projection.Apply(Key, Entry(4, 3, generation: "new-generation")).Code);
        Assert.Equal(2, projection.Current.Rows.Length);
        var saved = projection.Capture(Committed(projection));
        Assert.Equal("invalid-checkpoint", Projection().Restore(saved).Code);
        Assert.Equal("restored", Projection(signed: true).Restore(saved).Code);
        var refused = Projection();
        refused.Apply(Key, Entry());
        Assert.Equal("unverified-end", refused.Apply(Key, end).Code);
        Assert.Null(Assert.Single(refused.Current.Rows).End);
        var wrongExecution = Projection(signed: true);
        wrongExecution.Apply(Key, Entry(session: "other"));
        Assert.Equal("unverified-end", wrongExecution.Apply(Key, Entry(2, 2, kind: "end", session: "other")).Code);
    }

    [Fact]
    public void Gaps_and_corrupt_or_cross_scope_entries_never_partially_advance()
    {
        var good = Entry();
        foreach (var invalid in new[] { good with { Offset = 2 }, good with { Operation = Entry(sequence: 2).Operation },
            good with { Operation = good.Operation with { Producer = new(2, Publisher.Incarnation) } },
            good with { Operation = good.Operation with { OperationId = "rebound" } },
            good with { Operation = good.Operation with { SchemaVersion = 2 } },
            good with { Operation = good.Operation with { Content = "{" } },
            good with { Operation = good.Operation with { Class = EventClass.Field,
                OperationId = Id(Publisher, EventClass.Field, 1) } },
            good with { At = Observed.AddTicks(-1) } })
        {
            var projection = Projection();
            Assert.NotEqual("applied", projection.Apply(Key, invalid).Code);
            Assert.Equal(0, projection.Current.Offset);
            Assert.Empty(projection.Current.Rows);
        }
        Assert.Equal("missing-session", Projection().Apply(Key, Entry(kind: "fields")).Code);
        Assert.Equal("invalid-entry", Projection().Apply(Key with { Account = "other" }, good).Code);
    }

    [Fact]
    public void Checkpoints_bind_scope_version_cursors_integrity_and_exact_row_evidence()
    {
        var projection = Projection();
        projection.Apply(Key, Entry());
        var valid = projection.Current;
        foreach (var corrupt in new[] { valid with { Version = 2 }, valid with { Partition = Key with { Account = "other" } },
            valid with { Producer = new(2, Publisher.Incarnation) }, valid with { LifecycleRejectedThrough = 2 },
            valid with { FieldHighWater = 2 }, valid with { Offset = -1 },
            valid with { Rows = valid.Rows.Add(valid.Rows[0]) },
            valid with { Rows = [valid.Rows[0] with { Fields = valid.Rows[0].Fields.SetItem("state", new("idle", Observed, 2)) }] } })
        {
            var restored = Projection();
            Assert.Equal("invalid-checkpoint", restored.Restore(Save(corrupt)).Code);
            Assert.Equal(0, restored.Current.Offset);
        }
        var file = projection.Capture(Committed(projection));
        Assert.Equal("invalid-checkpoint", Projection().Restore(file with { Sha256 = new string('0', 64) }).Code);
        file.Bytes[0] ^= 1;
        Assert.Equal("invalid-checkpoint", Projection().Restore(file).Code);
        Assert.Throws<InvalidOperationException>(() => projection.Capture(Committed(projection) with { Offset = 2 }));
    }

    [Fact]
    public void Delayed_restore_cannot_replace_new_live_facts_and_replay_stays_contiguous()
    {
        var projection = Projection();
        projection.Apply(Key, Entry());
        var saved = projection.Capture(Committed(projection));
        projection.Apply(Key, Entry(2, kind: "fields", value: "busy"));
        Assert.Equal("already-started", projection.Restore(saved).Code);
        Assert.Equal("busy", Assert.Single(projection.Current.Rows).Fields["state"].Value);
        Assert.NotEqual("applied", projection.Apply(Key, Entry()).Code);
        Assert.Equal(2, projection.Current.Offset);
    }

    [Fact]
    public void Capacity_refuses_without_eviction_or_cursor_advance()
    {
        var projection = Projection(rows: 1);
        projection.Apply(Key, Entry());
        Assert.Equal("capacity", projection.Preview(Key, Entry(2, 2, session: "other")).Code);
        Assert.Equal("capacity", projection.Apply(Key, Entry(2, 2, session: "other")).Code);
        Assert.Equal(1, projection.Current.Offset);
        Assert.Equal("execution", Assert.Single(projection.Current.Rows).Session);
        Assert.Equal("capacity", Projection(bytes: 1).Apply(Key, Entry()).Code);
        Assert.Equal("invalid-checkpoint", Projection(bytes: 1).Restore(Save(projection.Current)).Code);
    }

    [Fact]
    public void Clock_skew_never_orders_or_stalls_committed_fields()
    {
        var projection = Projection();
        var future = Observed.AddHours(1);
        var entry = Entry() with { Operation = Entry().Operation with
        { Content = JsonSerializer.Serialize(new Change("start", future, ImmutableDictionary<string, string>.Empty.Add("state", "idle"))) } };
        Assert.Equal("applied", projection.Apply(Key, entry).Code);
        Assert.Equal(future, Assert.Single(projection.Current.Rows).Fields["state"].ObservedAt);
        Assert.Equal("applied", projection.Apply(Key, Entry(2, kind: "fields")).Code);
    }

    [Fact]
    public void Admission_preview_is_pure_and_a_full_row_budget_keeps_reserved_update_and_end_headroom()
    {
        var projection = Projection(signed: true, rows: 1);
        Assert.Equal("applied", projection.Preview(Key, Entry()).Code);
        Assert.Equal(0, projection.Current.Offset);
        projection.Apply(Key, Entry());
        Assert.Equal("applied", projection.Apply(Key, Entry(2, kind: "fields", value: new string('x', 4096))).Code);
        Assert.Equal("applied", projection.Preview(Key, Entry(3, 2, kind: "end")).Code);
        Assert.Null(Assert.Single(projection.Current.Rows).End);
        Assert.Equal("applied", projection.Apply(Key, Entry(3, 2, kind: "end")).Code);
        projection.Capture(Committed(projection, 2, 1));
        Assert.Throws<InvalidOperationException>(() => projection.Capture(Committed(projection)));
    }
}
