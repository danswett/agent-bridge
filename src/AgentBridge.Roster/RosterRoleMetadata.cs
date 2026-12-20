using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Roster;

// The session metadata envelope (fleet-registry-extension.md): displayRole, name, lifecycle, launch and assignment so far.
// A valid host claim is still descriptive and untrusted. Any problem refuses the whole record.
public static class RosterRoleMetadata
{
    static readonly Dictionary<string, string[]> Sources = new()
    {
        ["displayRole"] = ["launcher-claim", "person-claim"],
        ["name"] = ["launcher-claim", "person-claim", "host-observed"],
        ["lifecycle"] = ["launcher-claim"],
        ["launch"] = ["launcher-claim", "host-observed"],
        ["assignment"] = ["launcher-claim", "person-claim", "host-observed"],
    };

    // Every group this reader validates; fixtures pass it to exercise a group before the relay admits it.
    public static IReadOnlySet<string> Groups { get; } = Sources.Keys.ToHashSet(StringComparer.Ordinal);

    // The groups the relay advertises and so admits (#4969 R2): any other refuses the record. Only the activation slice widens it.
    public static IReadOnlySet<string> Advertised { get; } = new HashSet<string>(["displayRole"], StringComparer.Ordinal);

    // `named`: the row carries a top-level name, which a known name group describes.
    public static JsonElement Read(JsonElement value, bool named, IReadOnlySet<string>? groups = null)
    {
        groups ??= Advertised;
        var raw = value.GetRawText();
        if (Encoding.UTF8.GetByteCount(raw) + 12 > 1024) { throw new InvalidDataException("session metadata exceeds its byte budget"); }
        try
        {
            using var doc = StrictJson.Parse(Encoding.UTF8.GetBytes(raw), "metadata");
            var m = StrictJson.Object(doc.RootElement, "metadata");
            StrictJson.Members(m, ["o", .. Sources.Keys.Where(groups.Contains)], ["o"], "metadata");
            var observations = m.GetProperty("o");
            if (observations.ValueKind != JsonValueKind.Array || observations.GetArrayLength() is < 1 or > 7)
            { throw new InvalidDataException("invalid metadata observations"); }
            var used = new bool[observations.GetArrayLength()];
            foreach (var g in m.EnumerateObject())
            {
                if (g.Name == "o") { continue; }
                var group = g.Value;
                if (group.ValueKind != JsonValueKind.Array || group.GetArrayLength() != 2
                    || StrictJson.Integer(group[0], g.Name) is not { } index || index >= used.Length)
                { throw new InvalidDataException("invalid metadata group"); }
                used[index] = true;
                var o = observations[index];
                if (o.ValueKind != JsonValueKind.Array || o.GetArrayLength() != 5
                    || o[2].ValueKind != JsonValueKind.String || !Sources[g.Name].Contains(o[2].GetString()))
                { throw new InvalidDataException("invalid metadata observation"); }
                var payload = group[1];
                if (o[4].ValueKind == JsonValueKind.String && o[4].GetString() == "unknown")
                {
                    if (payload.ValueKind != JsonValueKind.Null) { throw new InvalidDataException("unknown group has a value"); }
                }
                else { Payload(g.Name, payload, named); }
            }
            foreach (var o in observations.EnumerateArray()) { Observation(o); }
            if (used.Contains(false)) { throw new InvalidDataException("unused metadata observation"); }
            return value.Clone();
        }
        catch (RosterFormatException e) { throw new InvalidDataException("invalid session metadata", e); }
    }

    static void Observation(JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Array || o.GetArrayLength() != 5
            || o[0].ValueKind != JsonValueKind.Number || o[0].GetRawText().Any(c => c is < '0' or > '9')
            || !o[0].TryGetInt64(out var number) || number is < 0 or > 9007199254740991
            || o[1].ValueKind != JsonValueKind.String || o[1].GetString() is not { Length: 20 } at
            || !DateTimeOffset.TryParseExact(at, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out _)
            || o[3].ValueKind != JsonValueKind.String || o[3].GetString() != "untrusted"
            || o[4].ValueKind != JsonValueKind.String || o[4].GetString() is not ("known" or "unknown"))
        { throw new InvalidDataException("invalid metadata observation"); }
    }

    static void Payload(string group, JsonElement payload, bool named)
    {
        StrictJson.Object(payload, group);
        switch (group)
        {
            case "displayRole":
                StrictJson.Members(payload, ["role", "roleId"], ["role"], group);
                if (StrictJson.String(payload.GetProperty("role"), "role") is not ("lead" or "builder" or "reviewer" or "helper" or "manual"))
                { throw new InvalidDataException("unknown display role"); }
                if (payload.TryGetProperty("roleId", out var id)) { RoleId.Parse(StrictJson.String(id, "roleId"), "roleId"); }
                break;
            case "name":
                StrictJson.Members(payload, ["source"], ["source"], group);
                if (!named || StrictJson.String(payload.GetProperty("source"), "source") is not ("person" or "launcher" or "import"))
                { throw new InvalidDataException("invalid name metadata"); }
                break;
            case "launch":
                StrictJson.Members(payload, ["requestId", "launcherKind", "launcherSessionId", "launcherActivationId", "leadSessionId", "leadActivationId"],
                    ["requestId", "launcherKind"], group);
                var kind = StrictJson.String(payload.GetProperty("launcherKind"), "launcherKind");
                var launcher = Pair(payload, "launcherSessionId", "launcherActivationId");
                Pair(payload, "leadSessionId", "leadActivationId");
                if (!IsUuid(StrictJson.String(payload.GetProperty("requestId"), "requestId"))
                    || kind is not ("person" or "agent") || (kind == "person" && launcher))
                { throw new InvalidDataException("invalid launch metadata"); }
                break;
            case "assignment":
                StrictJson.Members(payload, ["project", "provider", "repository", "refs", "branch", "head", "worktreeId", "statusRef"],
                    ["project", "provider", "repository", "refs"], group);
                var refs = payload.GetProperty("refs");
                if (StrictJson.String(payload.GetProperty("provider"), "provider") is not ("github" or "ado" or "other")
                    || !IsId(StrictJson.String(payload.GetProperty("project"), "project"))
                    || !IsId(StrictJson.String(payload.GetProperty("repository"), "repository"))
                    || !Optional(payload, "worktreeId", IsId) || !Optional(payload, "statusRef", IsId)
                    || !Optional(payload, "head", IsSha) || !Optional(payload, "branch", IsBranch)
                    || refs.ValueKind != JsonValueKind.Array || refs.GetArrayLength() > 4)
                { throw new InvalidDataException("invalid assignment metadata"); }
                foreach (var r in refs.EnumerateArray())
                {
                    StrictJson.Object(r, "refs");
                    StrictJson.Members(r, ["kind", "id", "head"], ["kind", "id"], "refs");
                    var refKind = StrictJson.String(r.GetProperty("kind"), "kind");
                    if (refKind is not ("issue" or "pr") || !IsId(StrictJson.String(r.GetProperty("id"), "id"))
                        || (r.TryGetProperty("head", out _) && refKind != "pr") || !Optional(r, "head", IsSha))
                    { throw new InvalidDataException("invalid assignment reference"); }
                }
                break;
            default:
                string[] members = ["class", "policyRef", "protected", "keepAlive", "endWhenIdle"];
                StrictJson.Members(payload, members, members, group);
                if (StrictJson.String(payload.GetProperty("class"), "class") is not ("persistent" or "reviewer-once" or "builder-assignment" or "manual")
                    || !IsId(StrictJson.String(payload.GetProperty("policyRef"), "policyRef")))
                { throw new InvalidDataException("invalid lifecycle metadata"); }
                foreach (var flag in members[2..]) { StrictJson.Bool(payload.GetProperty(flag), flag); }
                break;
        }
    }

    // Both members or neither; true when both are present.
    static bool Pair(JsonElement payload, string session, string activation)
    {
        var present = payload.TryGetProperty(session, out _);
        if (present != payload.TryGetProperty(activation, out _) || !Optional(payload, session, IsUuid) || !Optional(payload, activation, IsUuid))
        { throw new InvalidDataException("invalid launch pair"); }
        return present;
    }

    // An absent member passes; a present one must be a string the check accepts.
    static bool Optional(JsonElement obj, string name, Func<string, bool> check) =>
        !obj.TryGetProperty(name, out var e) || check(StrictJson.String(e, name));

    static bool IsUuid(string s) => s.Length == 36 && s.Select((c, i) => i is 8 or 13 or 18 or 23 ? c == '-' : c is (>= '0' and <= '9') or (>= 'a' and <= 'f')).All(x => x);

    static bool IsSha(string s) => s.Length is 40 or 64 && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    // A branch label: slash-separated segments of [A-Za-z0-9_.-], none `.` or `..`, never a path.
    static bool IsBranch(string s) => s.Length is >= 1 and <= 128 && s.Split('/').All(seg => seg.Length > 0 && seg is not ("." or "..")
        && seg.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-'));

    static bool IsId(string s) => s.Length is >= 1 and <= 128 && s.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');
}
