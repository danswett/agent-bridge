using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

// The opt-in Azure benchmark must not contend with other timed tests in the same process.
[CollectionDefinition("Roster reducer timing", DisableParallelization = true)]
public sealed class RosterReducerTimingCollection;

// https://github.com/danswett/agent-bridge/issues/6440: the ENG290 single-field update path, ported from its benchmark harness.
[Collection("Roster reducer timing")]
public sealed class RosterReducerTests(ITestOutputHelper output)
{
    static readonly DateTimeOffset Now = new(2026, 12, 9, 8, 0, 0, TimeSpan.Zero);
    const int Machines = 8;
    const string BenchmarkOptIn = "AGENT_BRIDGE_AZURE_ROSTER_BENCHMARK";

    [Fact]
    public void The_timing_benchmark_requires_explicit_Azure_performance_worker_opt_in()
    {
        var method = typeof(RosterReducerTests).GetMethod(nameof(A_single_field_update_at_5000_rows_and_100_columns_reads_back_under_100_ms_at_p99))!;
        var fact = Assert.Single(method.GetCustomAttributes(typeof(FactAttribute), false).Cast<FactAttribute>());
        Assert.Equal(Environment.GetEnvironmentVariable(BenchmarkOptIn) == "1", fact.Skip is null);
    }

    sealed class AzureRosterBenchmarkFactAttribute : FactAttribute
    {
        public AzureRosterBenchmarkFactAttribute()
        {
            if (Environment.GetEnvironmentVariable(BenchmarkOptIn) != "1")
            { Skip = $"Set {BenchmarkOptIn}=1 only on an approved Azure performance worker."; }
        }
    }

    [AzureRosterBenchmarkFact]
    [Trait("Category", "Performance")]
    public void A_single_field_update_at_5000_rows_and_100_columns_reads_back_under_100_ms_at_p99()
    {
        var fixture = new Fixture(5000, 100);
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: line => throw new InvalidOperationException(line));
        reader.AttachRegistry(fixture);
        const int Warmup = 5, Iterations = 100;
        var durations = new double[Iterations];
        long allocated = 0;
        for (var i = -Warmup; i < Iterations; i++)
        {
            var frame = fixture.PrepareNextUpdate();
            var before = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            fixture.Commit(frame);
            var found = Find(reader, Fixture.Id(1));
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            Assert.Equal(fixture.FirstState, found.GetProperty("session").GetProperty("state").GetString());
            if (i < 0) { continue; }
            durations[i] = elapsed;
            allocated += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Array.Sort(durations);
        double Percentile(double p) => durations[(int)Math.Ceiling(p * Iterations) - 1];
        output.WriteLine($"5000x100 update+read p50={Percentile(.50):F1} p95={Percentile(.95):F1} p99={Percentile(.99):F1} max={durations[^1]:F1} ms, {allocated / Iterations} bytes/op");
        Assert.True(Percentile(.99) < 100, $"p99 {Percentile(.99):F1} ms");
    }

    [Fact]
    public async Task An_update_reparses_only_the_changed_machine_and_keeps_other_rows_and_their_indexes()
    {
        var fixture = new Fixture(400, 30);
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(fixture);
        var before = (await reader.ReadScopedAsync(default)).Machines;
        Assert.Equal("working", Find(reader, Fixture.Id(1)).GetProperty("session").GetProperty("state").GetString());
        fixture.Commit(fixture.PrepareNextUpdate());
        var after = (await reader.ReadScopedAsync(default)).Machines;
        Assert.Equal("idle", Find(reader, Fixture.Id(1)).GetProperty("session").GetProperty("state").GetString());
        Assert.NotSame(before[0].Sessions, after[0].Sessions);
        Assert.NotSame(before[0].Sessions[0], after[0].Sessions[0]);
        for (var s = 1; s < before[0].Sessions.Count; s++) { Assert.Same(before[0].Sessions[s], after[0].Sessions[s]); }
        Assert.Equal(2, after[0].Order!.Value.Seq);
        for (var m = 1; m < Machines; m++) { Assert.Same(before[m], after[m]); }
        Assert.Equal(400, after.Sum(m => m.Sessions.Count));
    }

    [Fact]
    public async Task Rotating_session_updates_do_not_retain_historical_machine_frames()
    {
        var fixture = new Fixture(64, 30, retainedFields: true);
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(fixture);
        var frames = new List<JsonElement> { fixture.RegistrySnapshot!.Frames[0] };
        for (var i = 0; i < 8; i++)
        {
            var before = (await reader.ReadScopedAsync(default)).Machines[0].Sessions;
            var frame = fixture.PrepareNextUpdate(session: i);
            frames.Add(frame);
            fixture.Commit(frame);
            var after = (await reader.ReadScopedAsync(default)).Machines[0].Sessions;
            Assert.NotSame(before[i], after[i]);
            for (var s = 0; s < before.Count; s++) { if (s != i) { Assert.Same(before[s], after[s]); } }
        }
        foreach (var session in (await reader.ReadScopedAsync(default)).Machines[0].Sessions)
        {
            JsonElement[] values = [.. session.Evidence!.Copy().Values, session.Metadata!.Value, session.Decisions!.Get("state", Now)!.Value];
            foreach (var value in values)
            {
                Assert.All(frames, frame => Assert.False(
                    JsonMarshal.GetRawUtf8Value(frame).Overlaps(JsonMarshal.GetRawUtf8Value(value)),
                    "Retained session fields must not share a whole-machine frame buffer."));
            }
        }
    }

    [Fact]
    public async Task Presence_and_freshness_changes_still_reach_unchanged_frames()
    {
        var fixture = new Fixture(16, 20);
        var clock = new FakeTimeProvider(Now);
        var reader = new RelayFleetRoster(time: clock);
        reader.AttachRegistry(fixture);
        fixture.Presence(fixture.Snapshot with { Presence = [.. fixture.Snapshot.Presence.Select(p => p.Id == Fixture.Machine(1) ? p with { Name = "renamed" } : p)] });
        Assert.Equal("renamed", (await reader.ReadScopedAsync(default)).Machines[1].Name);
        fixture.Presence(fixture.Snapshot with { Presence = [.. fixture.Snapshot.Presence.Where(p => p.Id != Fixture.Machine(2))] });
        var gone = (await reader.ReadScopedAsync(default)).Machines[2];
        Assert.False(gone.Online);
        Assert.Equal(2, gone.Sessions.Count);
        clock.Advance(FleetRegistryReader.LiveWindow + TimeSpan.FromSeconds(1));
        fixture.Commit(fixture.PrepareNextUpdate(Now + FleetRegistryReader.LiveWindow + TimeSpan.FromSeconds(1)));
        var machines = (await reader.ReadScopedAsync(default)).Machines;
        Assert.True(machines[0].Online);
        Assert.All(machines.Skip(1), m => Assert.False(m.Online));
    }

    static JsonElement Find(RelayFleetRoster reader, string id)
    {
        var snapshot = reader.ReadForIdAsync(id, null, default).GetAwaiter().GetResult();
        // Same synthetic trust seam as the ENG290 harness and RosterSloTests.
        var trusted = snapshot with { Machines = [.. snapshot.Machines.Select(m => m with { Verified = true })] };
        var found = JsonSerializer.SerializeToElement(snapshot.CompleteRead(() => FleetList.Find(trusted, id, null)), ProtocolJson.Options);
        Assert.Equal("found", found.GetProperty("result").GetString());
        return found;
    }

    sealed class Fixture : ILocalFleetRegistry
    {
        readonly Dictionary<string, object?>[][] rows;
        long sequence = 1;
        DateTimeOffset at = Now;
        public string AccountId => "synthetic-account";
        public RelayRegistrySnapshot? RegistrySnapshot { get; private set; }
        public PresenceSnapshot Snapshot { get; private set; }
        public string? RegistryStreamError => null;
        public event Action? RegistryChanged;
        public event Action<IReadOnlyList<PresenceEntry>>? PresenceChanged;
        public string FirstState => (string)rows[0][0]["state"]!;

        public Fixture(int total, int columns, bool retainedFields = false)
        {
            rows = [.. Enumerable.Range(0, Machines).Select(m => Enumerable.Range(m * (total / Machines) + 1, total / Machines).Select(n => Row(n, columns)).ToArray())];
            if (retainedFields)
            {
                var stamp = Now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
                foreach (var row in rows.SelectMany(m => m))
                {
                    row["metadata"] = new { o = new object[][] { [1, stamp, "launcher-claim", "untrusted", "known"] }, displayRole = new object[] { 0, new { role = "helper" } } };
                    row["observations"] = new { state = new { quality = "known", revision = 1, source = "host-observed", observedAt = stamp, expiresAt = (Now + TimeSpan.FromSeconds(60)).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") } };
                }
            }
            Snapshot = new([.. Enumerable.Range(0, Machines).Select(m => new PresenceEntry(Machine(m), $"machine-{m}", "host", Now))], null);
            RegistrySnapshot = new("0000000000000001", 1, [.. Enumerable.Range(0, Machines).Select(Frame)]);
        }

        public static string Id(int n) => Guid.ParseExact($"{n:x16}{n:x16}", "N").ToString("D");
        public static string Machine(int n) => (n + 1).ToString("x32");

        static Dictionary<string, object?> Row(int n, int columns)
        {
            var stamp = Now.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");
            var row = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["id"] = n.ToString("x16"), ["node"] = $"agent_bridge_{n:x16}", ["sessionId"] = Id(n), ["name"] = $"session-{n}",
                ["state"] = n % 2 == 0 ? "idle" : "working", ["since"] = Now, ["model"] = "model", ["sessionRole"] = SessionRoles.OneShot,
                ["displayRole"] = n % 4 == 0 ? "builder" : "helper", ["stale"] = false, ["attention"] = new { kind = "none" }, ["openAsks"] = 0,
                ["unsentLength"] = 0, ["unsentHash"] = new string('0', 64), ["observedAt"] = stamp, ["lastReplyAt"] = stamp,
                ["provenance"] = new { source = "host-observed" }, ["senderVerified"] = true, ["startedAt"] = stamp,
                ["finished"] = new { state = "known", value = false },
            };
            for (var i = row.Count; i < columns; i++) { row.Add($"synthetic{i:000}", "0123456789abcdefghijklmn"); }
            return row;
        }

        JsonElement Frame(int machine) => JsonSerializer.SerializeToElement(new
        {
            machine = Machine(machine), online = true, name = $"machine-{machine}", lastSeen = at,
            record = new { v = 1, machine = Machine(machine), epoch = "0000000000000001", seq = sequence, at, truncated = false, sessions = rows[machine] },
        }, ProtocolJson.Options);

        public JsonElement PrepareNextUpdate(DateTimeOffset? stamp = null, int session = 0)
        {
            rows[0][session]["state"] = (string)rows[0][session]["state"]! == "working" ? "idle" : "working";
            sequence++;
            at = stamp ?? at;
            return Frame(0);
        }

        public void Commit(JsonElement frame)
        {
            RegistrySnapshot = new(RegistrySnapshot!.Generation, RegistrySnapshot.Revision + 1, RegistrySnapshot.Frames.SetItem(0, frame));
            RegistryChanged?.Invoke();
        }

        public void Presence(PresenceSnapshot snapshot)
        {
            Snapshot = snapshot;
            PresenceChanged?.Invoke(snapshot.Presence);
        }
    }
}
