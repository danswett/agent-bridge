using System.Text.Json;

namespace AgentBridge.App.Core;

// Which live session holds which role, from the relay's seat-read (role-ids.md, #4977 R9; pwa/js/role-seats.js is
// the same, rule for rule). A successor that takes a role's seat takes its predecessor's place in the list: its row
// key is the role's, not the session's (SessionOrder). Phase 1 trusts the relay's seat store, where only the machine
// hosting a session can claim a seat for it, and a claim is fenced by epoch; Phase 2 adds the person's signed succession.
public static class RoleSeats
{
    public const string Capability = "roleSeatsV1";

    // The row key of a role: a reserved host, a line feed and the role id, so a role's row roams as any row does.
    public const string RoleHost = "role";
    public static string RoleKey(string roleId) => SessionOrder.KeyOf(RoleHost, roleId);

    // seats: the seat-result's seats. Session id (lower case) to role id, for the seats held now. A seat that is
    // malformed, or a session said to hold two roles, counts for nothing: it keeps its own row.
    public static IReadOnlyDictionary<string, string> HoldersFrom(JsonElement seats)
    {
        var held = new Dictionary<string, string>(StringComparer.Ordinal);
        var twice = new HashSet<string>(StringComparer.Ordinal);
        if (seats.ValueKind != JsonValueKind.Array) { return held; }
        foreach (var s in seats.EnumerateArray())
        {
            if (s.ValueKind != JsonValueKind.Object || Text(s, "roleId") is not { } role || !Uuid(role)
                || !s.TryGetProperty("binding", out var b) || b.ValueKind != JsonValueKind.Object || Text(b, "state") != "active"
                || Text(b, "holderSessionId")?.ToLowerInvariant() is not { } id || !Uuid(id)) { continue; }
            if (held.TryGetValue(id, out var was) && was != role) { twice.Add(id); }
            held[id] = role;
        }
        foreach (var id in twice) { held.Remove(id); }
        return held;
    }

    static string? Text(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Lower-case hex, 8-4-4-4-12, as the PWA's pattern.
    static bool Uuid(string s) => s.Length == 36 && s.Select((c, i) => i is 8 or 13 or 18 or 23 ? c == '-' : c is (>= '0' and <= '9') or (>= 'a' and <= 'f')).All(x => x);
}
