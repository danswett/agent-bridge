using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Roster;

// A session's lifecycle group (#8951 R4c): the launcher's recorded claim under the person's approved policy.
public readonly record struct RosterLifecycle(string Class, string PolicyRef, bool Protected, bool KeepAlive, bool EndWhenIdle);

// The session metadata envelope (fleet-registry-extension.md): displayRole, name, lifecycle, launch, assignment, queue and usage.
// A valid host claim is still descriptive and untrusted. Any problem refuses the whole record.
public static class RosterRoleMetadata
{
    static readonly Dictionary<string, string[]> Sources = new()
    {
        ["displayRole"] = ["launcher-claim", "person-claim"],
        ["name"] = ["launcher-claim", "person-claim", "host-observed"],
        ["lifecycle"] = ["launcher-claim"],
        ["launch"] = ["launcher-claim", "host-observed"],
        // #9727: session-claim is the session's own fleet.assign, for assignment only; untrusted like every host-origin source.
        ["assignment"] = ["launcher-claim", "person-claim", "host-observed", "session-claim"],
        ["queue"] = ["host-observed"],
        ["usage"] = ["host-observed"],
    };

    // Every group this reader validates; fixtures pass it to exercise a group before the relay admits it.
    public static IReadOnlySet<string> Groups { get; } = Sources.Keys.ToHashSet(StringComparer.Ordinal);

    // The groups the relay advertises and so admits (#4969 R2h): every one validated here. Any other refuses the record at ingress.
    public static IReadOnlySet<string> Advertised => Groups;

    // `named`: the row carries a top-level name, which a known name group describes.
    // `retain`: a host keeps a publication carrying a group it does not know, and drops that group (Refs #8996); with no
    // known group left the metadata is absent (null). `reencoded`: the value has been rewritten since the relay measured it
    // (RelayRegistryCache), so its budget is the shortest encoding.
    public static JsonElement? Read(JsonElement value, bool named, IReadOnlySet<string>? groups = null, bool retain = false, bool reencoded = false) =>
        Envelope(value, "session", 1 + "\"metadata\":".Length, 1024, 7, Sources, (groups ?? Advertised).Contains, (group, payload, o) => Payload(group, payload, named, o), retain, reencoded);

    static int Shortest(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => 1 + e.EnumerateObject().Sum(p => Text(p.Name) + 2 + Shortest(p.Value)) + (e.EnumerateObject().Any() ? 0 : 1),
        JsonValueKind.Array => 1 + e.EnumerateArray().Sum(v => Shortest(v) + 1) + (e.GetArrayLength() > 0 ? 0 : 1),
        JsonValueKind.String => Text(e.GetString()!),
        _ => e.GetRawText().Length,
    };

    static int Text(string s) => 2 + Encoding.UTF8.GetByteCount(s) + s.Sum(c => c is '"' or '\\' or '\b' or '\f' or '\n' or '\r' or '\t' ? 1 : c < ' ' ? 5 : 0);

    // The launch (#4972 R4a) and assignment (R4b) groups, from the host's committed records, and the lifecycle group (#8951 R4c), the
    // recorded claim under the person's policy; null with none. A launch record is
    // re-read for each publish, which revalidates it, so the observation carries the publish time; a bound record never changes,
    // so its revision is fixed. Assignment names who wrote it and its store revision; no provider is observed yet, so it is unknown.
    public static JsonElement? Session((Guid Request, string LauncherKind)? launch, (string Source, long Revision)? assignment, RosterLifecycle? lifecycle, string observedAt)
    {
        var o = new JsonArray();
        var envelope = new JsonObject { ["o"] = o };
        if (launch is { } l)
        {
            o.Add(new JsonArray(1, observedAt, "host-observed", "untrusted", "known"));
            envelope["launch"] = new JsonArray(o.Count - 1, new JsonObject { ["requestId"] = l.Request.ToString("D"), ["launcherKind"] = l.LauncherKind });
        }
        if (assignment is { } a)
        {
            o.Add(new JsonArray(a.Revision, observedAt, a.Source, "untrusted", "unknown"));
            envelope["assignment"] = new JsonArray(o.Count - 1, null);
        }
        if (lifecycle is { } c)
        {
            o.Add(new JsonArray(1, observedAt, "launcher-claim", "untrusted", "known"));
            envelope["lifecycle"] = new JsonArray(o.Count - 1, new JsonObject
            {
                ["class"] = c.Class, ["policyRef"] = c.PolicyRef, ["protected"] = c.Protected, ["keepAlive"] = c.KeepAlive, ["endWhenIdle"] = c.EndWhenIdle,
            });
        }
        if (o.Count == 0) { return null; }
        using var doc = JsonDocument.Parse(envelope.ToJsonString());
        return Read(doc.RootElement, named: false);
    }

    // The shared envelope: `o` plus closed groups, each [index, value] using an observation from that group's sources.
    // `charged` is the key, its colon and the comma before it; `admitted` filters the groups this caller accepts.
    internal static JsonElement? Envelope(JsonElement value, string what, int charged, int budget, int maxObservations,
        Dictionary<string, string[]> sources, Func<string, bool> admitted, Action<string, JsonElement, JsonElement> payload, bool retain = false, bool reencoded = false)
    {
        var raw = value.GetRawText();
        int size;
        // A re-encoder may escape what the wire sent plain (`+` as \u002B); the shortest encoding never exceeds what the relay measured.
        try { size = reencoded ? Shortest(value) : Encoding.UTF8.GetByteCount(raw); }
        catch (InvalidOperationException) { throw new InvalidDataException($"invalid {what} metadata text"); }
        if (size + charged > budget) { throw new InvalidDataException($"{what} metadata exceeds its byte budget"); }
        try
        {
            using var doc = StrictJson.Parse(Encoding.UTF8.GetBytes(raw), "metadata");
            var m = StrictJson.Object(doc.RootElement, "metadata");
            bool Foreign(string name) => retain && name != "o" && !sources.ContainsKey(name);
            StrictJson.Members(m, ["o", .. sources.Keys.Where(admitted), .. m.EnumerateObject().Select(p => p.Name).Where(Foreign)], ["o"], "metadata");
            var observations = m.GetProperty("o");
            if (observations.ValueKind != JsonValueKind.Array || observations.GetArrayLength() < 1 || observations.GetArrayLength() > maxObservations)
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
                if (Foreign(g.Name)) { continue; }
                var o = observations[index];
                if (o.ValueKind != JsonValueKind.Array || o.GetArrayLength() != 5
                    || o[2].ValueKind != JsonValueKind.String || !sources[g.Name].Contains(o[2].GetString()))
                { throw new InvalidDataException("invalid metadata observation"); }
                Observation(o);
                if (o[4].GetString() == "unknown")
                {
                    if (group[1].ValueKind != JsonValueKind.Null) { throw new InvalidDataException("unknown group has a value"); }
                }
                else if (o[4].GetString() == "partial" && g.Name != "usage") { throw new InvalidDataException("only usage may be partial"); }
                else { payload(g.Name, StrictJson.Object(group[1], g.Name), o); }
            }
            foreach (var o in observations.EnumerateArray()) { Observation(o); }
            if (used.Contains(false)) { throw new InvalidDataException("unused metadata observation"); }
            if (!m.EnumerateObject().Any(p => Foreign(p.Name))) { return value.Clone(); }
            // Keep only the observations a known group uses, renumbered in their order, so the result reads again.
            var kept = m.EnumerateObject().Where(p => p.Name != "o" && !Foreign(p.Name)).ToList();
            if (kept.Count == 0) { return null; }
            var at = kept.Select(p => p.Value[0].GetInt32()).Distinct().Order().Select((old, i) => (old, i)).ToDictionary(x => x.old, x => x.i);
            var members = m.EnumerateObject().Where(p => !Foreign(p.Name)).Select(p => p.Name == "o"
                ? "\"o\":[" + string.Join(",", at.Keys.Select(i => observations[i].GetRawText())) + "]"
                : $"\"{p.Name}\":[{at[p.Value[0].GetInt32()]},{p.Value[1].GetRawText()}]");
            using var known = JsonDocument.Parse("{" + string.Join(",", members) + "}");
            return known.RootElement.Clone();
        }
        catch (RosterFormatException e) { throw new InvalidDataException($"invalid {what} metadata", e); }
    }

    static void Observation(JsonElement o)
    {
        if (o.ValueKind != JsonValueKind.Array || o.GetArrayLength() != 5
            || !IsCount(o[0]) || !IsTime(o[1], out _)
            || o[3].ValueKind != JsonValueKind.String || o[3].GetString() != "untrusted"
            || o[4].ValueKind != JsonValueKind.String || o[4].GetString() is not ("known" or "unknown" or "partial"))
        { throw new InvalidDataException("invalid metadata observation"); }
    }

    // An integer 0..2^53-1 in plain digits.
    internal static bool IsCount(JsonElement e) => e.ValueKind == JsonValueKind.Number && e.GetRawText().All(c => c is >= '0' and <= '9')
        && e.TryGetInt64(out var n) && n <= 9007199254740991;

    internal static bool IsTime(JsonElement e, out DateTimeOffset at)
    {
        at = default;
        return e.ValueKind == JsonValueKind.String && e.GetString() is { Length: 20 } s
            && DateTimeOffset.TryParseExact(s, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
    }

    static void Payload(string group, JsonElement payload, bool named, JsonElement o)
    {
        switch (group)
        {
            case "displayRole":
                StrictJson.Members(payload, ["role", "roleId"], ["role"], group);
                if (StrictJson.String(payload.GetProperty("role"), "role") is not ("lead" or "builder" or "reviewer" or "helper" or "manual"))
                { throw new InvalidDataException("unknown display role"); }
                if (payload.TryGetProperty("roleId", out var id)) { RoleId.Parse(StrictJson.String(id, "roleId"), "roleId"); }
                break;
            case "name":
                StrictJson.Members(payload, ["source", "cleared"], ["source"], group);
                var source = StrictJson.String(payload.GetProperty("source"), "source");
                // A clear is the person's own versioned tombstone over a row with no name (R3b, #4971).
                var cleared = payload.TryGetProperty("cleared", out var c) && (c.ValueKind == JsonValueKind.True
                    ? true : throw new InvalidDataException("cleared must be true"));
                if (cleared ? named || source != "person" || o[2].GetString() != "person-claim"
                    : !named || source is not ("person" or "launcher" or "import"))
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
                    || !IsRepository(StrictJson.String(payload.GetProperty("repository"), "repository"))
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
            case "queue":
                StrictJson.Members(payload, ["depth", "oldestAt"], ["depth", "oldestAt"], group);
                IsTime(o[1], out var observed);
                var oldest = payload.GetProperty("oldestAt");
                if (StrictJson.Integer(payload.GetProperty("depth"), "depth") is not { } depth
                    || (depth == 0 ? oldest.ValueKind != JsonValueKind.Null : !IsTime(oldest, out var since) || since > observed))
                { throw new InvalidDataException("invalid queue metadata"); }
                break;
            case "usage":
                StrictJson.Members(payload, ["buckets", "coverage"], ["buckets", "coverage"], group);
                var buckets = payload.GetProperty("buckets");
                var coverage = StrictJson.String(payload.GetProperty("coverage"), "coverage");
                if (coverage is not ("complete" or "partial" or "unknown") || (coverage == "partial") != (o[4].GetString() == "partial")
                    || buckets.ValueKind != JsonValueKind.Array || buckets.GetArrayLength() > 4
                    || (buckets.GetArrayLength() == 0 && coverage != "complete"))
                { throw new InvalidDataException("invalid usage metadata"); }
                foreach (var u in buckets.EnumerateArray())
                {
                    string[] fields = ["provider", "unit", "used", "scale", "windowId"];
                    StrictJson.Object(u, "buckets");
                    StrictJson.Members(u, fields, fields, "buckets");
                    if (!IsId(StrictJson.String(u.GetProperty("provider"), "provider")) || !IsId(StrictJson.String(u.GetProperty("windowId"), "windowId"))
                        || StrictJson.String(u.GetProperty("unit"), "unit") is not ("tokens" or "credits")
                        || !IsCount(u.GetProperty("used")) || StrictJson.Integer(u.GetProperty("scale"), "scale") is not (>= 0 and <= 9))
                    { throw new InvalidDataException("invalid usage bucket"); }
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

    // An id, or an owner/name label as a provider names it (#8950): two 1-100 character segments of [A-Za-z0-9_.-], neither starting with `.`, 128 characters in all, never a path or URL.
    static bool IsRepository(string s) => IsId(s) || s.Length <= 128 && s.Split('/') is [var owner, var name]
        && new[] { owner, name }.All(seg => seg.Length is > 0 and <= 100 && seg[0] != '.'
            && seg.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-'));

    // A branch label: slash-separated segments of [A-Za-z0-9_.-], none `.` or `..`, never a path.
    static bool IsBranch(string s) => s.Length is >= 1 and <= 128 && s.Split('/').All(seg => seg.Length > 0 && seg is not ("." or "..")
        && seg.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '.' or '-'));

    internal static bool IsId(string s) => s.Length is >= 1 and <= 128 && s.All(c => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-');
}
