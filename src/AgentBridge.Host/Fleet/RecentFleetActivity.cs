using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

// Authenticated incoming messages are routing evidence, never roster verification or delivery readiness.
internal sealed class RecentFleetActivity(Func<string?> identityAccount, object accountGate, TimeProvider? time = null)
{
    internal static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    internal const string Source = "authenticated-message";
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Dictionary<(string Machine, string Node), (FleetSession Session, long Seen)> seen = [];
    string? account;

    void Refresh()
    {
        var current = identityAccount();
        if (account != current) { seen.Clear(); account = current; }
        foreach (var key in seen.Where(p => clock.GetElapsedTime(p.Value.Seen) >= Window).Select(p => p.Key).ToList()) { seen.Remove(key); }
    }

    internal void Observe(LiteChannel from, VerifiedEnvelope envelope)
    {
        lock (accountGate)
        {
            Refresh();
            var principal = envelope.Body.Principal;
            if (string.IsNullOrEmpty(account) || from.Account != account || principal.Kind != "agent"
                || !FleetSessionMatch.IsId(principal.Session)) { return; }
            var full = FleetSessionId.IsCanonical(principal.Session) ? principal.Session : null;
            var node = full is not null ? "agent_bridge_" + full.Replace("-", "")[..16]
                : principal.Session.Length == 16 ? "agent_bridge_" + principal.Session : principal.Session;
            var since = DateTimeOffset.FromUnixTimeSeconds(envelope.Body.IssuedAt);
            if (seen.TryGetValue((from.PeerId, node), out var prior) && prior.Session.SessionId == full && prior.Session.Since > since)
            { since = prior.Session.Since; }
            // Decision 4 (#6397): not a state. The row is unknown, with the activity as a routing hint.
            seen[(from.PeerId, node)] = (new(node, null, "unknown", since, SessionId: full) { Activity = new(Source, since) }, clock.GetTimestamp());
        }
    }

    internal IReadOnlyList<FleetMachine> Read(string scope, string id, string? machine)
    {
        lock (accountGate)
        {
            Refresh();
            if (account != scope) { return []; }
            return seen.Where(p => (machine is null || p.Key.Machine == machine)
                    && FleetSessionMatch.MatchesId(p.Key.Node, p.Value.Session.SessionId, id))
                .GroupBy(p => p.Key.Machine).Select(g => new FleetMachine(g.Key, true, g.Select(p => p.Value.Session).ToArray())
                { MessagingTrust = LiteFleetRoster.Trust }).ToList();
        }
    }
}
