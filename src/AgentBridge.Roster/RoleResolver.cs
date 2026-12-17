namespace AgentBridge.Roster;

public enum RoleEvidenceSource { Unknown, Person, Host, Session }

public sealed record LocalRoleEvidence(RoleId RoleId, SessionId? HolderSessionId,
    RoleEvidenceSource Source, DateTimeOffset ObservedAt, DateTimeOffset ExpiresAt, bool? HolderEnded);

/// <summary>
/// Supplies a complete immutable host-local snapshot, without I/O or producer waits.
/// Source is observed by the host from its person/host assignment path, never supplied by a session.
/// This is an input contract, not a producer or an authenticated wire format.
/// </summary>
public interface ILocalRoleEvidence
{
    IReadOnlyList<LocalRoleEvidence> Read();
}

public enum RoleResolveRefusal
{
    UnknownRole, NoHolder, Ambiguous, HolderEnded, HolderStale, UntrustedEvidence, InvalidEvidence
}

public abstract record RoleResolveResult
{
    private RoleResolveResult() { }
    public sealed record Holder(SessionId SessionId) : RoleResolveResult;
    public sealed record Refused(RoleResolveRefusal Reason) : RoleResolveResult;
}

/// <summary>
/// Pure host-local seat lookup only; a result grants no execution rights and is not a send fence.
/// Cross-machine resolution waits for issue 4969 registry role-metadata transport and Beta P0 B2
/// durable CAS. Neither prerequisite is supplied here; no CLI, routing or producer consumes this.
/// See docs/design/roster-contract.md (role routing and V freshness) and roster-anchor.md.
/// </summary>
public static class RoleResolver
{
    public static RoleResolveResult Resolve(RoleId roleId, ILocalRoleEvidence evidence, TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ArgumentNullException.ThrowIfNull(clock);
        if (!ValidId(roleId.Value)) { return new RoleResolveResult.Refused(RoleResolveRefusal.UnknownRole); }
        var matches = evidence.Read().Where(row => row.RoleId == roleId).Take(2).ToArray();
        if (matches.Length == 0) { return new RoleResolveResult.Refused(RoleResolveRefusal.UnknownRole); }
        // Conflicting records never elect a holder by order, apparent freshness or liveness.
        if (matches.Length != 1) { return new RoleResolveResult.Refused(RoleResolveRefusal.Ambiguous); }
        var row = matches[0];
        if (row.Source is not (RoleEvidenceSource.Person or RoleEvidenceSource.Host))
        {
            return new RoleResolveResult.Refused(RoleResolveRefusal.UntrustedEvidence);
        }
        if (row.ExpiresAt <= row.ObservedAt) { return new RoleResolveResult.Refused(RoleResolveRefusal.InvalidEvidence); }
        var now = clock.GetUtcNow();
        if (row.ObservedAt > now || now >= row.ExpiresAt || now - row.ObservedAt >= TimeSpan.FromSeconds(60))
        {
            return new RoleResolveResult.Refused(RoleResolveRefusal.HolderStale);
        }
        if (row.HolderSessionId is not { } holder) { return new RoleResolveResult.Refused(RoleResolveRefusal.NoHolder); }
        if (!ValidId(holder.Value) || holder.Value == roleId.Value)
        {
            return new RoleResolveResult.Refused(RoleResolveRefusal.InvalidEvidence);
        }
        if (row.HolderEnded is null) { return new RoleResolveResult.Refused(RoleResolveRefusal.HolderStale); }
        if (row.HolderEnded.Value) { return new RoleResolveResult.Refused(RoleResolveRefusal.HolderEnded); }
        return new RoleResolveResult.Holder(holder);
    }

    static bool ValidId(string value)
    {
        try { RoleClaim.Uuid4(value, "local role evidence"); return true; }
        catch (RosterFormatException) { return false; }
    }
}
