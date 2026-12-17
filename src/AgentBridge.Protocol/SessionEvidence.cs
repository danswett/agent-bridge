using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Protocol;

// Shared ingress/read validation; only this closed projection can become extension data.
public sealed class SessionEvidence
{
    // The relay advertises this in ready.capabilities when its allow-list takes the evidence members; a host sends them only then.
    public const string RelayCapability = "rosterEvidence";
    public static IReadOnlyCollection<string> Members { get; } = Array.AsReadOnly(new[]
        { "stale", "attention", "openAsks", "unsentLength", "unsentHash", "observedAt", "lastReplyAt", "provenance", "senderVerified", "owner", "pr", "finished", "startedAt", "error" });
    readonly Dictionary<string, JsonElement> fields;
    SessionEvidence(Dictionary<string, JsonElement> fields) => this.fields = fields;
    public Dictionary<string, JsonElement> Copy() => new(fields);

    public static SessionEvidence? Read(JsonElement session, bool futureAttention = false)
    {
        var result = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var p in session.EnumerateObject())
        {
            if (!Members.Contains(p.Name)) { continue; }
            var v = p.Value;
            var valid = p.Name switch
            {
                "stale" => Boolean(v),
                "error" => session.TryGetProperty("errorSupport", out var support) && support.ValueKind == JsonValueKind.String && support.GetString() == "durable-v1"
                    ? RosterDurableError.Valid(v) : LaneErrors.Valid(v),
                "openAsks" or "unsentLength" => v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0,
                "unsentHash" => Hash(v),
                "startedAt" => v.ValueKind == JsonValueKind.String && v.GetString() is { Length: 20 } started
                    && DateTimeOffset.TryParseExact(started, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _),
                "observedAt" or "lastReplyAt" => v.ValueKind == JsonValueKind.String && v.GetString() is { } stamp
                    && (stamp.Length == 20 || stamp.Length is >= 22 and <= 28 && stamp[19] == '.' && stamp[20..^1].All(char.IsAsciiDigit))
                    && DateTimeOffset.TryParseExact(stamp,
                    ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _),
                "senderVerified" => Boolean(v) || Text(v, "unknown"),
                "attention" => Only(v, "kind") && v.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
                    && k.GetString() is { Length: > 0 and <= 32 } && (futureAttention || Kind(k)),
                "provenance" => Only(v, "source", "sendMarker", "unsentHash") && v.TryGetProperty("source", out var source)
                    && Text(source, "host-observed", "relay-supplied") && (!v.TryGetProperty("sendMarker", out var marker) || Boolean(marker))
                    && (!v.TryGetProperty("unsentHash", out var hash) || Hash(hash)),
                "owner" or "pr" or "finished" => Outcome(p.Name, v),
                _ => false,
            };
            if (!valid || !result.TryAdd(p.Name, v.Clone())) { throw new InvalidDataException("refused: invalid session evidence"); }
            if (p.Name == "attention" && !Kind(v.GetProperty("kind")))
            {
                result[p.Name] = JsonSerializer.SerializeToElement(new { kind = "unknown" });
            }
        }
        if (result.TryGetValue("provenance", out var proof) && proof.TryGetProperty("unsentHash", out var proofHash)
            && result.TryGetValue("unsentHash", out var composerHash) && proofHash.GetString() != composerHash.GetString())
        {
            throw new InvalidDataException("refused: inconsistent session evidence");
        }
        return result.Count == 0 ? null : new(result);
    }

    // The A1 owner, pr and finished evidence (v1-sessions.md): unknown is never confirmed none or
    // false, so each state carries exactly its own member. A principal is display text from
    // another host, held to printable ASCII like a session name.
    public static bool Outcome(string member, JsonElement v) =>
        v.ValueKind == JsonValueKind.Object && v.TryGetProperty("state", out var state) && state.ValueKind == JsonValueKind.String
        && state.GetString() switch
        {
            "unknown" => Only(v, "state"),
            "none" => member == "pr" && Only(v, "state"),
            "known" => member switch
            {
                "owner" => Only(v, "state", "principal") && v.TryGetProperty("principal", out var who) && who.ValueKind == JsonValueKind.String
                    && who.GetString() is { Length: > 0 and <= 128 } principal && principal.All(c => c is >= ' ' and <= '~'),
                "pr" => Only(v, "state", "number") && v.TryGetProperty("number", out var pr) && pr.ValueKind == JsonValueKind.Number
                    && pr.TryGetInt32(out var number) && number > 0,
                "finished" => Only(v, "state", "value") && v.TryGetProperty("value", out var done) && Boolean(done),
                _ => false,
            },
            _ => false,
        };

    static bool Boolean(JsonElement v) => v.ValueKind is JsonValueKind.True or JsonValueKind.False;
    static bool Text(JsonElement v, params string[] choices) => v.ValueKind == JsonValueKind.String && choices.Contains(v.GetString(), StringComparer.Ordinal);
    static bool Kind(JsonElement v) => Text(v, "none", "question", "approval", "trust", "permission", "unknown");
    static bool Hash(JsonElement v) => v.ValueKind == JsonValueKind.String && v.GetString() is { Length: 64 } h
        && h.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
    static bool Only(JsonElement v, params string[] names)
    {
        if (v.ValueKind != JsonValueKind.Object) { return false; }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        return v.EnumerateObject().All(p => names.Contains(p.Name, StringComparer.Ordinal) && seen.Add(p.Name));
    }
}
public static class LaneErrors
{
    public const string RelayCapability = "registryLaneErrors";
    static readonly JsonElement Composer = JsonSerializer.Deserialize<JsonElement>("""{"kind":"not-responding","code":"lane-parked","reason":"composer-unverified"}""");
    static readonly JsonElement Foreign = JsonSerializer.Deserialize<JsonElement>("""{"kind":"not-responding","code":"lane-parked","reason":"foreign-draft"}""");
    public static bool Valid(JsonElement value) => value.ValueKind == JsonValueKind.Object && (JsonElement.DeepEquals(value, Composer) || JsonElement.DeepEquals(value, Foreign));
}
