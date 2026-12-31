using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed class FleetDecisionFields
{
    static readonly string[] Members = ["state", "errorSupport", "error", "finished", "owner", "pr", "openAsks", "unsentLength", "senderVerified"];
    readonly Dictionary<string, (JsonElement Value, JsonElement Observation)> fields = new(StringComparer.Ordinal);
    string? publishedState;

    internal static FleetDecisionFields Read(JsonElement row, long revision = 0)
    {
        var result = new FleetDecisionFields();
        var stale = Single(row, "stale");
        var observations = Single(row, "observations");
        // Decision 1 (#6397): a row from a widened-stamp publisher carries no observations envelope, so the reader builds one
        // from its fieldObservedAt stamps. A row that says stale, or brings its own envelope, is read as it says.
        if (stale is null && observations is null && Synthesized(row, revision) is { } built) { (stale, observations) = (False, built); }
        if (stale is not { ValueKind: JsonValueKind.False } || observations is not { ValueKind: JsonValueKind.Object }) { return result; }
        result.publishedState = Single(row, "state") is { ValueKind: JsonValueKind.String } state ? Normalized(state.GetString()) : null;
        foreach (var member in Members)
        {
            if (Single(row, member) is { } value && Single(observations.Value, member) is { } observation)
            {
                // The legacy alias is a waiting row (Decision 4), under the same observation and freshness.
                var read = member == "state" && value.ValueKind == JsonValueKind.String && value.GetString() == RegistrySessionStates.AwaitingAnswer ? Waiting : value.Clone();
                result.fields.Add(member, (read, observation.Clone()));
            }
        }
        return result;
    }

    static readonly JsonElement False = JsonSerializer.SerializeToElement(false);
    static readonly JsonElement Waiting = JsonSerializer.SerializeToElement("waiting");

    static string? Normalized(string? state) => state == RegistrySessionStates.AwaitingAnswer ? "waiting" : state;

    // Each decision member's stamp becomes {quality: known, revision: the record seq, source: the catalog's, observedAt: the
    // stamp, expiresAt: the stamp plus its catalog freshness profile} (roster-contract.md profiles). No stamp, no observation.
    static JsonElement? Synthesized(JsonElement row, long revision)
    {
        RosterFieldObservedAt? stamps;
        try { stamps = RosterFieldObservedAt.Read(row); }
        catch (InvalidDataException) { return null; }
        if (stamps is null) { return null; }
        var times = new Dictionary<string, DateTimeOffset>(stamps.Others ?? new Dictionary<string, DateTimeOffset>(), StringComparer.Ordinal) { ["state"] = stamps.State };
        var built = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var member in Members)
        {
            if (!times.TryGetValue(member, out var at) || RosterFieldCatalog.Fields.FirstOrDefault(f => f.Name == member) is not { Name: not null } field) { continue; }
            var lifetime = field.Freshness switch
            {
                'S' => TimeSpan.FromSeconds(3), 'L' => TimeSpan.FromSeconds(30), 'U' => TimeSpan.FromMinutes(5), 'T' => TimeSpan.FromMinutes(15),
                _ => TimeSpan.FromSeconds(60),
            };
            // A stamp too late to carry its lifetime is no observation, never an overflow that fails the whole read.
            if (at > DateTimeOffset.MaxValue - lifetime) { continue; }
            built[member] = new { quality = "known", revision = Math.Max(0, revision), source = field.Source,
                observedAt = Stamp(at), expiresAt = Stamp(at + lifetime) };
        }
        return built.Count == 0 ? null : JsonSerializer.SerializeToElement(built);
    }

    static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    internal JsonElement? Get(string member, DateTimeOffset now)
    {
        if (!fields.TryGetValue(member, out var field) || !Observed(field.Observation, member, now)) { return null; }
        var value = field.Value;
        var valid = member switch
        {
            "state" => value.ValueKind == JsonValueKind.String && KnownState(value.GetString()) && value.GetString() != "unknown",
            "errorSupport" => value.ValueKind == JsonValueKind.String && value.GetString() == "durable-v1",
            "error" => value.ValueKind == JsonValueKind.Null
                ? field.Observation.GetProperty("source").GetString() == "host-observed" : ValidError(value, now),
            "finished" or "owner" or "pr" => SessionEvidence.Outcome(member, value) && value.GetProperty("state").GetString() != "unknown",
            "openAsks" or "unsentLength" => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0,
            "senderVerified" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            _ => false,
        };
        return valid ? value : null;
    }

    static readonly TimeSpan[] Windows = [TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(60)];

    // Every instant at which a Get or State answer can change (#5704): each test in Observed and ValidError flips at one of these,
    // so between two neighbouring edges the decision is constant. Extra edges only shorten a cached answer's life.
    internal IEnumerable<DateTimeOffset> Edges()
    {
        foreach (var (value, observation) in fields.Values)
        {
            if (observation.ValueKind != JsonValueKind.Object) { continue; }
            if (Time(Single(observation, "expiresAt"), out var expiry)) { yield return expiry; }
            if (!Time(Single(observation, "observedAt"), out var at)) { continue; }
            yield return at;
            foreach (var window in Windows)
            { if (at <= DateTimeOffset.MaxValue - window) { yield return at + window; } }
            if (value.ValueKind == JsonValueKind.Object && Time(Single(value, "since"), out var since)) { yield return since; }
        }
    }

    internal string State(DateTimeOffset now)
    {
        if (!KnownState(publishedState) || Get("errorSupport", now) is null || Get("error", now) is not { } error) { return "unknown"; }
        // Durable error wins even when the activity observation is stale; omission never clears it.
        if (error.ValueKind != JsonValueKind.Null) { return "errored"; }
        return publishedState != "errored" && Get("state", now) is { } state ? state.GetString()! : "unknown";
    }

    static bool KnownState(string? state) => state is "working" or "waiting" or "idle" or "ending" or "errored" or "unknown";

    static JsonElement? Single(JsonElement obj, string name)
    {
        if (obj.ValueKind != JsonValueKind.Object) { return null; }
        JsonElement? result = null;
        foreach (var property in obj.EnumerateObject())
        {
            if (!property.NameEquals(name)) { continue; }
            if (result.HasValue) { return null; }
            result = property.Value;
        }
        return result;
    }

    static bool Time(JsonElement? value, out DateTimeOffset at)
    {
        at = default;
        return value is { ValueKind: JsonValueKind.String } text && text.GetString() is { } stamp && stamp.EndsWith('Z')
            && (stamp.Length == 20 || stamp.Length is >= 22 and <= 28 && stamp[19] == '.' && stamp[20..^1].All(char.IsAsciiDigit))
            && DateTimeOffset.TryParseExact(stamp, ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
    }

    static bool Observed(JsonElement observation, string member, DateTimeOffset now) =>
        observation.ValueKind == JsonValueKind.Object
        && observation.EnumerateObject().All(p => p.Name is "quality" or "revision" or "source" or "observedAt" or "expiresAt")
        && Single(observation, "quality") is { ValueKind: JsonValueKind.String } quality && quality.GetString() == "known"
        && Single(observation, "revision") is { ValueKind: JsonValueKind.Number } revision && revision.TryGetInt64(out var number) && number >= 0
        && Single(observation, "source") is { ValueKind: JsonValueKind.String } source
        && source.GetString() is "host-observed" or "relay-supplied" or "person-verified" or "provider-verified"
        && Time(Single(observation, "observedAt"), out var at) && at <= now
        && Time(Single(observation, "expiresAt"), out var expiry) && now < expiry && expiry > at
        && now - at < TimeSpan.FromSeconds(member is "unsentLength" or "senderVerified" ? 3 : 60);

    static bool ValidError(JsonElement value, DateTimeOffset now)
    {
        if (value.ValueKind != JsonValueKind.Object
            || value.EnumerateObject().Any(p => p.Name is not ("kind" or "category" or "code" or "provider" or "since" or "retryAt"))
            || Single(value, "kind") is not { ValueKind: JsonValueKind.String } kind
            || Single(value, "category") is not { ValueKind: JsonValueKind.String } category
            || category.GetString() is not ("other" or "auth" or "rate" or "quota" or "model" or "network")
            || Single(value, "code") is not { ValueKind: JsonValueKind.String } code
            || !Time(Single(value, "since"), out var since) || since > now) { return false; }
        var expected = kind.GetString() switch { "error" => category.GetString(), "sign-in-needed" => "sign-in-needed", "not-responding" => "not-responding", _ => null };
        if (value.TryGetProperty("provider", out _)
            && (Single(value, "provider") is not { ValueKind: JsonValueKind.String } provider
                || provider.GetString() is not { Length: > 0 and <= 128 } id || id.Any(c => c is < ' ' or > '~'))) { return false; }
        if (value.TryGetProperty("retryAt", out _) && !Time(Single(value, "retryAt"), out _)) { return false; }
        return expected is not null && code.GetString() == expected;
    }
}

public sealed partial class FleetList
{
    // #5704 (roster cut 10): a published machine is immutable, so its counts hold until the roster republishes it (a new instance)
    // or now crosses a decision edge. Keyed by instance and dropped with it.
    sealed record CachedCounts(DateTimeOffset? DecisionAt, DateTimeOffset From, DateTimeOffset Until, IReadOnlyDictionary<string, int> Counts);
    static readonly ConditionalWeakTable<FleetMachine, CachedCounts> countsCache = new();

    static IReadOnlyDictionary<string, int>? DecisionCounts(FleetMachine machine, DateTimeOffset now, DateTimeOffset? decisionAt = null)
    {
        if (!machine.Online || !machine.HasRegistryRecord || machine.Truncated || machine.Order is not { } order
            || (order.At - now).Duration() > FleetRegistryReader.LiveWindow
            || (order.At - (decisionAt ?? now)).Duration() > FleetRegistryReader.LiveWindow) { return null; }
        // A decision time inside the cached [From, Until) sees the same states as now, so it counts the same as none: a page's
        // first read (none) and its recheck (observedAt) share one scan instead of evicting each other.
        if (countsCache.TryGetValue(machine, out var cached) && cached.From <= now && now < cached.Until
            && (cached.DecisionAt == decisionAt || (Within(cached, decisionAt) && Within(cached, cached.DecisionAt))))
        { return cached.Counts; }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal)
        { ["working"] = 0, ["waiting"] = 0, ["idle"] = 0, ["ending"] = 0, ["errored"] = 0, ["unknown"] = 0 };
        var (from, until) = (DateTimeOffset.MinValue, DateTimeOffset.MaxValue);
        foreach (var session in machine.Sessions)
        {
            var state = session.Decisions?.State(now) ?? "unknown";
            if (decisionAt is { } initial && session.Decisions?.State(initial) != state) { state = "unknown"; }
            counts[state]++;
            foreach (var edge in session.Decisions?.Edges() ?? [])
            {
                if (edge <= now) { if (edge > from) { from = edge; } }
                else if (edge < until) { until = edge; }
            }
        }
        countsCache.AddOrUpdate(machine, new(decisionAt, from, until, counts));
        return counts;
    }

    static bool Within(CachedCounts cached, DateTimeOffset? at) => at is not { } t || (cached.From <= t && t < cached.Until);
}
