using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal static class FleetSessionMatch
{
    public static bool Active(string state) => state is "idle" or "working" or "waiting" or "agents" or "shell" or "errored" or "parked" or RegistrySessionStates.AwaitingAnswer;
    // An unknown row may route a send only with an activity hint (Decision 4): plain unknown stays inactive.
    public static bool Routable(string state, bool activity) => Active(state) || state == "unknown" && activity;
    public static bool IsId(string? id) => FleetSessionId.IsCanonical(id)
        || id is { Length: 16 } && Hex(id)
        || id is { Length: 29 } && id.StartsWith("agent_bridge_", StringComparison.Ordinal) && Hex(id[13..]);

    static bool Hex(string id) => id.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool MatchesId(string? node, string? sessionId, string id) =>
        IsId(id) && (FleetSessionId.IsCanonical(id) ? FleetSessionId.ForNode(sessionId, node) == id
            : node == (id.Length == 16 ? "agent_bridge_" + id : id));

    public static bool Matches(FleetSession session, string id) =>
        IsId(id) && Routable(session.State, session.Activity is not null)
        && !IsStale(session)
        && MatchesId(session.Node, session.SessionId, id);

    public static bool IsStale(FleetSession session) =>
        session.Evidence?.Copy().TryGetValue("stale", out var stale) == true && stale.ValueKind == System.Text.Json.JsonValueKind.True;
}
