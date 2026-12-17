using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// Chief S53 (Dec 13): a person-started coordinator claims its catalog role's seat from inside the session, as a launch into that
// role does once it registers (RoleSeatLaunchHook). The session is the one the connection's live agent credential names, never one
// the caller says; the role must be in this host's role catalog (fleet.roles), whose kind is the seat's class. The relay applies
// the launch-time holder checks: a seat another session holds is refused "held", a session this host does not publish
// "not-allowed". A claimed seat is renewed by the host's seat client until the session goes.
public sealed class RoleSeatSelfClaim(AgentCredentials? credentials, IRoleSeatClient? seats, Func<IReadOnlyList<FleetRole>> catalog,
    AgentAuditLog? audit = null)
{
    public const string Op = "fleet.seat-claim";
    const int MaxActivations = 256;
    // One activation per session and role on this host: claiming again while holding the seat re-adopts the binding, not "held".
    readonly ConcurrentDictionary<(string Session, string Role), string> activations = new();

    public async Task<object> HandleAsync(IProtocolChannel channel, JsonElement data, CancellationToken ct = default)
    {
        credentials?.CheckScriptOperation(channel, Op);
        if (credentials is null || seats is null) { throw new InvalidOperationException($"refused: {Op} isn't available on this host"); }
        if (credentials.Of(channel) is not { Kind: "session" } caller)
        { throw new InvalidOperationException($"refused: {Op} is for a session's own agent connection that has passed agent.hello"); }
        var scopes = AgentProtocol.Scopes.ToList();
        if (scopes.IndexOf(caller.Scope) < scopes.IndexOf(AgentProtocol.ScopeReadReply))
        { throw new InvalidOperationException($"refused: {Op}: this agent's credential has scope '{caller.Scope}'; it needs at least '{AgentProtocol.ScopeReadReply}'"); }
        var name = data.ValueKind == JsonValueKind.Object && data.EnumerateObject().Count() == 1 && data.TryGetProperty("role", out var r)
            && r.ValueKind == JsonValueKind.String && LaunchProtocol.IsRole(r.GetString()) ? r.GetString()! : null;
        if (name is null) { throw new InvalidOperationException($"refused: {Op} needs one catalog role name (letters, digits and hyphens, up to 64)"); }
        var role = catalog().FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"refused: {Op} role {name} is not in this host's role catalog");
        LocalApi.AuditAgentAction(credentials, caller, Op, "fleet", "attempted", audit);
        var key = (caller.Session, role.Name.ToLowerInvariant());
        var activation = activations.TryGetValue(key, out var held) ? held : Guid.NewGuid().ToString("D");
        var claim = await seats.ClaimAsync(role.Name, role.Kind, caller.Session, activation, ct);
        if (claim.Error is { } why) { throw new InvalidOperationException($"refused: {Op} role {role.Name}: seat {why}"); }
        // Only a claimed seat's activation is kept, never evicted; past the cap a claim still works but a re-claim may answer held.
        if (held is null && activations.Count < MaxActivations) { activations.TryAdd(key, activation); }
        return new { role = role.Name, roleClass = role.Kind, roleId = claim.RoleId, epoch = claim.Epoch };
    }
}
