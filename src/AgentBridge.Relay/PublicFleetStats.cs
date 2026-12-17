using System.Globalization;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Relay;

// Only an account-scoped SessionRegistry.Read result, captured under its RegistryStream gate,
// may feed this reducer. It has no route, timer, collection or publication authority.
public static class PublicFleetStats
{
    public const int Schema = 1, WorkingBucketSeconds = 30, CostBucketSeconds = 300;
    public const int MaxResponseBytes = 2048, WorkingLifetimeSeconds = 300;
    public const string Available = "available", Unavailable = "unavailable";
    public const string TimeZone = "America/Los_Angeles";
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly PublicRoleCounts Empty = new(null, null, null);

    public static PublicWorkingMetric Reduce(
        IReadOnlyList<(string Machine, string Json, DateTimeOffset LastSeen, bool Fresh)> records,
        DateTimeOffset now)
    {
        var sessions = new Dictionary<(string Machine, string Session), (string? Role, string State)>();
        DateTimeOffset? watermark = null;
        foreach (var (machine, json, lastSeen, fresh) in records)
        {
            using var doc = JsonDocument.Parse(json);
            var record = doc.RootElement;
            if (record.GetProperty("truncated").GetBoolean()) { return Missing(); }
            if (!fresh || now - lastSeen > RosterFields.HeartbeatWindow) { continue; }
            if (record.TryGetProperty("view", out _)) { return Missing(); }
            if (lastSeen > now) { return Missing(); }
            if (watermark is null || lastSeen < watermark) { watermark = lastSeen; }
            foreach (var s in record.GetProperty("sessions").EnumerateArray())
            {
                var role = s.TryGetProperty("displayRole", out var r) ? r.GetString() : null;
                var state = s.GetProperty("state").GetString()!;
                // A working session with no display role is unattributed: it counts in no role and never blanks the metric
                // (Chief S53, Dec 14; it blanked the people tile whenever one role-less session worked).
                if (!s.TryGetProperty("sessionId", out var id))
                {
                    // A legacy short id cannot prove distinct activations.
                    if (state == "working" && role is "builder" or "reviewer" or "lead") { return Missing(); }
                    continue;
                }
                var fullId = id.GetString();
                if (FleetSessionId.ForNode(fullId, s.GetProperty("node").GetString()) is null) { return Missing(); }
                var key = (machine, fullId!);
                var value = (role, state);
                if (sessions.TryGetValue(key, out var prior) && prior != value) { return Missing(); }
                sessions[key] = value;
            }
        }
        if (watermark is null) { return Missing(); }
        var counts = new PublicRoleCounts(Count("builder"), Count("reviewer"), Count("lead"));
        return new(WorkingBucketSeconds, Stamp(watermark.Value),
            Stamp(watermark.Value.AddSeconds(WorkingLifetimeSeconds)), Available, counts);

        int Count(string role) => sessions.Values.Count(s => s.State == "working" && s.Role == role);
    }

    public static PublicWorkingMetric Missing() => new(WorkingBucketSeconds, null, null, Unavailable, Empty);

    // Rebuild an allowlisted envelope; registry JSON and identifiers never reach serialization.
    public static byte[] Serialize(PublicWorkingMetric working)
    {
        var snapshot = new PublicFleetSnapshot(Schema, working,
            new(CostBucketSeconds, null, null, null, TimeZone, null, Unavailable, Empty));
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, Json);
        if (bytes.Length > MaxResponseBytes) { throw new InvalidOperationException("public-stats-size"); }
        return bytes;
    }

    static string Stamp(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

public sealed record PublicRoleCounts(int? Builders, int? Reviewers, int? Leads);
public sealed record PublicWorkingMetric(int BucketSeconds, string? AsOf, string? ExpiresAt, string State, PublicRoleCounts ByRole);
public sealed record PublicCostMetric(int BucketSeconds, string? AsOf, string? ExpiresAt, string? Day,
    string TimeZone, string? Unit, string State, PublicRoleCounts ByRole);
public sealed record PublicFleetSnapshot(int Schema, PublicWorkingMetric Working, PublicCostMetric CostPerMergeToday);
