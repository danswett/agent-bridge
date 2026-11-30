using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// What agent.renew answers: the credential as it now stands and whether it moved, or why it was refused.
public sealed record AgentRenewDecision(AgentCredential? Credential, bool Renewed, string? Refusal);

// agent.renew (design/agent-principals.md §3.3, owner decision 2026-11-29): the session that holds a credential extends it.
// Only the expiry moves, to at most a lifetime from now, so repeating it adds nothing. Fail closed: whatever can't be
// verified is refused, and a refusal changes nothing (it never removes a record; the other paths keep their own rules).
public sealed partial class AgentCredentials
{
    // agents.credentialDays as config.json says now, or null when it can't be read with confidence.
    readonly Func<int?>? renewalDays;

    // The audit runs before anything is written, outside the gate; if it throws, nothing changes.
    internal AgentRenewDecision Renew(IProtocolChannel channel, ProcessAncestry connected, Action<AgentCredential> audit)
    {
        if (!connections.TryGetValue(channel, out var c)) { return NotRenewed(null, "this connection has no agent credential", connected); }
        if (c.Script) { return NotRenewed(c, "script credentials do not renew", connected); }
        Record? held;
        lock (gate)
        {
            if (problem is not null) { return NotRenewed(c, "the credential store is unavailable", connected); }
            var now = time.GetUtcNow();
            held = records.FirstOrDefault(r => r.Credential.Id == c.CredentialId && r.Credential.ExpiresAt > now);
        }
        if (held is not { Credential: { Kind: "session" } credential }) { return NotRenewed(c, "the credential is no longer live", connected); }
        // A deliberate narrowing: a scope that can launch (none is issued today) waits for its own decision.
        if (credential.Scope is not (AgentProtocol.ScopeRead or AgentProtocol.ScopeReadReply)) { return NotRenewed(c, "this scope is not renewable", connected); }
        // The caller is read again now: the connect-time chain is a moment the caller chose.
        var caller = connected.Processes is [{ Id: > 0, StartedAt: { } at } self, ..]
            && reread(self.Id) is { Processes: [var again, ..] } current && again.Id == self.Id && again.StartedAt == at ? current : null;
        if (caller is null) { return NotRenewed(c, "the caller could not be read again", connected); }
        if (NotInside(credential, held.Hash, caller) is { } outside) { return NotRenewed(c, outside, caller); }
        const string gone = "the session's process has ended or could not be read";
        if (!rootAlive(credential.RootPid, credential.RootStartUtc)) { return NotRenewed(c, gone, caller); }
        if ((renewalDays is null ? DefaultDays : renewalDays()) is not { } days) { return NotRenewed(c, "the renewal policy could not be read", caller); }
        var lifetime = TimeSpan.FromDays(Math.Clamp(days, 1, DefaultDays));
        var target = time.GetUtcNow() + lifetime;
        // Worth a write only for a day's gain (half a one-day lifetime), so repeats cost nothing.
        if (target - credential.ExpiresAt < TimeSpan.FromHours(Math.Min(24, lifetime.TotalHours / 2))) { return new(credential, false, null); }
        try { audit(credential); }
        catch (Exception) { NotRenewed(c, "the audit log could not be written", caller); throw; }
        if (!rootAlive(credential.RootPid, credential.RootStartUtc)) { return NotRenewed(c, gone, caller); }
        lock (gate)
        {
            // Looked up again by id and hash: a revoke or a resume that landed meanwhile wins.
            var now = time.GetUtcNow();
            var i = problem is null ? records.FindIndex(r => r.Hash == held.Hash && r.Credential.Id == credential.Id && r.Credential.ExpiresAt > now) : -1;
            if (i < 0) { return NotRenewed(c, "the credential is no longer live", caller); }
            var before = records[i];
            var after = before.Credential with { ExpiresAt = target > before.Credential.ExpiresAt ? target : before.Credential.ExpiresAt };
            records[i] = before with { Credential = after };
            try { Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                records[i] = before;
                return NotRenewed(c, "the renewal could not be saved", caller);
            }
            log($"agent credentials: renewed {after.Id} for {PrincipalOf(after)}: expiry {before.Credential.ExpiresAt.UtcDateTime:s}Z -> {after.ExpiresAt.UtcDateTime:s}Z; caller chain {Chain(caller)}");
            return new(after, true, null);
        }
    }

    AgentRenewDecision NotRenewed(Connection? c, string why, ProcessAncestry caller)
    {
        var whose = c is null ? "" : $"; credential {c.CredentialId}; principal {c.Principal}";
        log($"agent credentials: refused agent.renew: {why}{whose}; caller chain {Chain(caller)}");
        return new(null, false, why);
    }
}
