using System.Text.Json;

namespace AgentBridge.Protocol;

// The session a launch replaces, as replaces: "<canonical session id>", published under rosterReplacesV1. The id is exactly
// what the launcher supplied (fleet launch --replaces), never a name and never matched or guessed. Display only: it grants nothing.
// Slice D: replacesChain is that id, then the chain its own row published when the launch was made, under rosterReplacesChainV1,
// so a send to an older id still finds the live session once the ones between have ended (docs/protocol/roster.md).
public static class RosterReplaces
{
    public const string RelayCapability = "rosterReplacesV1";
    public const string Member = "replaces";
    public const string ChainCapability = "rosterReplacesChainV1";
    public const string ChainMember = "replacesChain";
    public const int MaxChain = 8;

    // Absent, or a canonical full session id.
    public static bool ValidRow(JsonElement row) => !row.TryGetProperty(Member, out var id)
        || id.ValueKind == JsonValueKind.String && FleetSessionId.IsCanonical(id.GetString());

    // The valid id, else null.
    public static string? Read(JsonElement row) => row.TryGetProperty(Member, out var id) && ValidRow(row) ? id.GetString() : null;

    // Absent, or 2 to 8 distinct canonical ids that start with the row's replaces and never name the row's own session.
    public static bool ValidChainRow(JsonElement row)
    {
        if (!row.TryGetProperty(ChainMember, out var chain)) { return true; }
        if (chain.ValueKind != JsonValueKind.Array || chain.GetArrayLength() is < 2 or > MaxChain) { return false; }
        var ids = chain.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).ToArray();
        var self = row.TryGetProperty("sessionId", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        return Read(row) is { } first && ValidChain(first, ids, self);
    }

    public static bool ValidChain(string replaces, IReadOnlyList<string?> chain, string? self) =>
        chain.Count is >= 2 and <= MaxChain && chain[0] == replaces && chain.All(FleetSessionId.IsCanonical)
        && chain.Distinct(StringComparer.Ordinal).Count() == chain.Count && (self is null || !chain.Contains(self));

    // The valid chain, else null.
    public static IReadOnlyList<string>? ReadChain(JsonElement row) =>
        row.TryGetProperty(ChainMember, out var chain) && ValidChainRow(row) ? [.. chain.EnumerateArray().Select(e => e.GetString()!)] : null;

    // A launch's chain: the id it replaces, then that session's own chain, stopping at a repeat, a bad id, its own session or the cap.
    // Null when nothing older is known, since replaces alone says the same, and when replaces itself is not canonical or is its own session.
    public static IReadOnlyList<string>? Chain(string replaces, IEnumerable<string> older, string? self)
    {
        if (!FleetSessionId.IsCanonical(replaces) || replaces == self) { return null; }
        var chain = new List<string> { replaces };
        foreach (var id in older)
        {
            if (chain.Count == MaxChain || !FleetSessionId.IsCanonical(id) || id == self || chain.Contains(id)) { break; }
            chain.Add(id);
        }
        return chain.Count >= 2 ? chain : null;
    }
}