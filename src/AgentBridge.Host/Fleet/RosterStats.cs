using System.Globalization;
using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Roster performance and reliability (owner decision, Dec 15): every roster read and every fleet.list and fleet.find call is counted
// with its outcome, so a miss is a rate (85 of how many?), with latency percentiles, the publication delay (a change to its put),
// roster-caused launch refusals, and the record count and staleness. Counters and fixed codes only: never an id, name, account or
// message. `agent-bridge-host roster stats` reads it (HostOps.RosterStats); Line() is the fixed-key log line the host writes every
// LineEvery for the fleet telemetry collector.
internal sealed class RosterStats(TimeProvider time)
{
    public static readonly TimeSpan LineEvery = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan SlowCall = TimeSpan.FromMilliseconds(250);
    readonly object gate = new();
    readonly DateTimeOffset since = time.GetUtcNow();
    long listCalls, listOk, listSlow, published;
    readonly Dictionary<string, long> findOutcomes = new(StringComparer.Ordinal), refusals = new(StringComparer.Ordinal);
    readonly Samples listMs = new(), findMs = new(), publishMs = new();

    // The last Capacity values, for percentiles of recent behaviour without unbounded memory.
    internal sealed class Samples
    {
        const int Capacity = 1024;
        readonly long[] values = new long[Capacity];
        int count, next;
        public void Add(TimeSpan value) { values[next] = (long)Math.Max(0, value.TotalMilliseconds); next = (next + 1) % Capacity; count = Math.Min(count + 1, Capacity); }
        public long? Percentile(int p)
        {
            if (count == 0) { return null; }
            var sorted = values[..count].Order().ToArray();
            return sorted[Math.Clamp((int)Math.Ceiling(p / 100.0 * count) - 1, 0, count - 1)];
        }
    }

    public void FleetList(bool ok, TimeSpan total)
    {
        lock (gate) { listCalls++; if (ok) { listOk++; } if (total >= SlowCall) { listSlow++; } listMs.Add(total); }
    }

    // outcome: fleet.find's fixed outcome word (found, notFound, registryIncomplete, cancelled, unavailable, ...).
    public void FleetFind(string outcome, TimeSpan total)
    {
        lock (gate) { findOutcomes[outcome] = findOutcomes.GetValueOrDefault(outcome) + 1; findMs.Add(total); }
    }

    // cause: FleetRemoteLaunchSender.RosterCause's fixed word.
    public void RosterRefused(string cause)
    {
        lock (gate) { refusals[cause] = refusals.GetValueOrDefault(cause) + 1; }
    }

    public void Published(TimeSpan delay)
    {
        lock (gate) { published++; publishMs.Add(delay); }
    }

    public sealed record ReadsView(long Total, long Ok, IReadOnlyDictionary<string, long> Misses, long? P50Ms, long? P95Ms);
    public sealed record CallsView(long Total, long Ok, long Slow, long? P50Ms, long? P95Ms);
    public sealed record FindView(long Total, IReadOnlyDictionary<string, long> Outcomes, long? P50Ms, long? P95Ms);
    public sealed record PublicationView(long Published, long? DelayP50Ms, long? DelayP95Ms);
    public sealed record RecordsView(int Machines, int Online, int WithRecord, long? StaleP50S, long? StaleMaxS);
    public sealed record View(DateTimeOffset Since, DateTimeOffset At, ReadsView Reads, CallsView FleetList, FindView FleetFind,
        IReadOnlyDictionary<string, long> Refusals, PublicationView Publication, RecordsView? Records);

    // machines: the roster as last published (not a read, so it is not counted); null while there is none.
    public View Read(RosterReadMetrics reads, IReadOnlyList<FleetMachine>? machines)
    {
        var now = time.GetUtcNow();
        var r = reads.Detail;
        RecordsView? records = null;
        if (machines is not null)
        {
            var ages = machines.Where(m => m.Online && m.HasRegistryRecord && m.Order is not null)
                .Select(m => (long)Math.Max(0, (now - m.Order!.Value.At).TotalSeconds)).Order().ToArray();
            records = new(machines.Count, machines.Count(m => m.Online), machines.Count(m => m.HasRegistryRecord),
                ages.Length == 0 ? null : ages[(ages.Length - 1) / 2], ages.Length == 0 ? null : ages[^1]);
        }
        lock (gate)
        {
            return new(since, now, new(r.Reads, r.Reads - r.Misses, r.ByCause, r.P50Ms, r.P95Ms),
                new(listCalls, listOk, listSlow, listMs.Percentile(50), listMs.Percentile(95)),
                new(findOutcomes.Values.Sum(), new Dictionary<string, long>(findOutcomes), findMs.Percentile(50), findMs.Percentile(95)),
                new Dictionary<string, long>(refusals), new(published, publishMs.Percentile(50), publishMs.Percentile(95)), records);
        }
    }

    // The roster health member (rosterStatsV1, owner Dec 15): a band word only; the figures stay in the log line and E2E reads.
    // poor or degraded when the read miss rate, a p95 latency or the stalest record crosses its limit; ok otherwise and before
    // MinReads reads. Refusals are left out: they are cumulative and would pin the band.
    internal const long MinReads = 20;
    public static string Band(View v)
    {
        var missPercent = v.Reads.Total >= MinReads ? (v.Reads.Total - v.Reads.Ok) * 100 / v.Reads.Total : 0;
        long list = v.FleetList.P95Ms ?? 0, find = v.FleetFind.P95Ms ?? 0, publish = v.Publication.DelayP95Ms ?? 0, stale = v.Records?.StaleMaxS ?? 0;
        if (missPercent >= 25 || list >= 2000 || find >= 5000 || publish >= 5000 || stale >= 300) { return "poor"; }
        if (missPercent >= 5 || list >= (long)SlowCall.TotalMilliseconds || find >= 1000 || publish >= 1000 || stale >= 60) { return "degraded"; }
        return "ok";
    }

    // The figures a pinned person reads in diagnostics.get, end to end only: sums, never the cause or outcome keys.
    public static DiagnosticsRoster Diagnostics(View v) => new(v.Since, v.Reads.Total, v.Reads.Total - v.Reads.Ok, v.Reads.P95Ms,
        v.FleetList.Total, v.FleetList.Total - v.FleetList.Ok, v.FleetList.Slow, v.FleetList.P95Ms, v.FleetFind.Total, v.FleetFind.P95Ms,
        v.Refusals.Values.Sum(), v.Publication.Published, v.Publication.DelayP95Ms, v.Records?.Machines, v.Records?.Online, v.Records?.StaleMaxS);

    // One host.log line of fixed keys; counts are since the host started.
    public static string Line(View v)
    {
        var s = new StringBuilder("roster stats:");
        void Add(string key, object? value) => s.Append(CultureInfo.InvariantCulture, $" {key}={value?.ToString() ?? "-"}");
        Add("reads", v.Reads.Total); Add("read_ok", v.Reads.Ok); Add("read_miss", v.Reads.Total - v.Reads.Ok);
        foreach (var (cause, n) in v.Reads.Misses.OrderBy(p => p.Key, StringComparer.Ordinal)) { Add("miss_" + cause, n); }
        Add("read_p50_ms", v.Reads.P50Ms); Add("read_p95_ms", v.Reads.P95Ms);
        Add("list", v.FleetList.Total); Add("list_ok", v.FleetList.Ok); Add("list_slow", v.FleetList.Slow);
        Add("list_p50_ms", v.FleetList.P50Ms); Add("list_p95_ms", v.FleetList.P95Ms);
        Add("find", v.FleetFind.Total);
        foreach (var (outcome, n) in v.FleetFind.Outcomes.OrderBy(p => p.Key, StringComparer.Ordinal)) { Add("find_" + outcome, n); }
        Add("find_p50_ms", v.FleetFind.P50Ms); Add("find_p95_ms", v.FleetFind.P95Ms);
        Add("refused", v.Refusals.Values.Sum());
        foreach (var (cause, n) in v.Refusals.OrderBy(p => p.Key, StringComparer.Ordinal)) { Add("refused_" + cause, n); }
        Add("published", v.Publication.Published); Add("publish_p50_ms", v.Publication.DelayP50Ms); Add("publish_p95_ms", v.Publication.DelayP95Ms);
        Add("machines", v.Records?.Machines); Add("online", v.Records?.Online); Add("records", v.Records?.WithRecord);
        Add("stale_p50_s", v.Records?.StaleP50S); Add("stale_max_s", v.Records?.StaleMaxS);
        return s.ToString();
    }
}
