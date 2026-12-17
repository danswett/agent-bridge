using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// What a tokenless agent.hello came to (#7427): a credential (Issued when this incarnation got its record now, which is audited),
// a session not discovered yet (RetryAfterMs), or a refusal with one of the closed codes.
public sealed record AgentAncestryDecision(AgentCredential? Accepted, bool Issued, int? RetryAfterMs, string? Refusal);

// A Copilot session the host did not launch (started at a terminal, resumed, or running from before an update) is attributed by
// process ancestry alone (design/agent-principals.md §3.5.1): the caller's chain, read in full by the host, must hold exactly one live
// Copilot session's own process (id and start time). Nothing the caller says is read. Its record is an ordinary session credential
// whose hash no token matches, so it expires, is replaced by a resume, ends with its process and is revoked as any other.
public sealed partial class AgentCredentials
{
    public const string AncestryLaunch = "ancestry";
    public const string RevokedFileName = "agent-credentials-revoked.json";
    public const int PendingRetryMs = 2000;
    const int MaxRevoked = 1024;

    // A session incarnation a person revoked: ancestry attributes it no more until it ends or is resumed (a new process).
    // Expired: a launched or adopted credential expired while this process ran; it holds for the whole session while the process runs.
    sealed record RevokedIncarnation(string Session, int Pid, DateTimeOffset StartedAt, bool Expired = false);
    sealed record SavedRevoked(int Version, RevokedIncarnation[] Revoked);

    List<RevokedIncarnation>? revoked;
    bool revokedRead;

    // audited: writes the attribution's audit row; a new record is saved and used only once it returns true.
    public AgentAncestryDecision Attribute(ProcessAncestry ancestry, IReadOnlyList<(string Session, SessionProcess Process)> sessions, bool agentCaller,
        Func<AgentCredential, bool>? audited = null)
    {
        var chain = ancestry.Processes;
        bool InChain(int pid, DateTimeOffset at) => pid > 0 && chain.Any(p => p.Id == pid && p.StartedAt is { } s && (s - at).Duration() <= StartSlack);
        if (!agentCaller) { return AncestryRefused("outside-session", "the caller is not inside an agent session", ancestry); }
        // A walk that stopped early, or a session's pid in it with an unreadable start, may hide a second session (MailboxReader.Bind's rule).
        if (chain.Count == 0 || !ancestry.Complete || sessions.Any(s => chain.Any(p => p.Id == s.Process.Id && (p.StartedAt is null || s.Process.StartedAt is null))))
        { return AncestryRefused("ancestry-unreadable", "the caller's ancestry could not be read in full", ancestry); }
        var matches = sessions.Where(s => s.Process.Id > 0 && chain.Any(p => p.Id == s.Process.Id && (p.StartedAt!.Value - s.Process.StartedAt!.Value).Duration() <= StartSlack)).ToArray();
        if (matches.Length > 1) { return AncestryRefused("ancestry-ambiguous", "more than one session's process is among the caller's ancestors", ancestry); }
        static bool Copilot(PeerProcess p) => Path.GetFileNameWithoutExtension(AgentAncestry.FileName(p.Image)) is { } n && n.Equals("copilot", StringComparison.OrdinalIgnoreCase);
        if (matches.Length == 0)
        {
            // A Copilot CLI the host has not discovered yet (it registers its session a moment after it starts): ask again shortly.
            if (chain.Any(Copilot)) { return new AgentAncestryDecision(null, false, PendingRetryMs, null); }
            return AncestryRefused("outside-session", "no discovered Copilot session's process is among the caller's ancestors", ancestry);
        }
        var (session, process) = matches[0];
        // A Copilot CLI nearer the caller than the match is not discovered yet: the match may be a wrapper that holds a lock in another
        // session's folder (#7427, seen live with ROSTER), so never attribute through it. Once the nearer one is discovered both match: ambiguous.
        if (chain.TakeWhile(p => p.Id != process.Id).Any(Copilot)) { return new AgentAncestryDecision(null, false, PendingRetryMs, null); }
        var started = process.StartedAt!.Value;
        if (!ValidSession(session) || !rootAlive(process.Id, started)) { return AncestryRefused("outside-session", "the session's process is not running", ancestry); }
        string hash;
        AgentCredential credential;
        lock (gate)
        {
            if (problem is not null) { return AncestryRefused("store-unavailable", $"the credential store is unavailable: {problem}", ancestry); }
            // Expiry first: a launched or adopted credential that just expired blocks its process.
            var now = time.GetUtcNow();
            Prune(now);
            RevokeEnded(rootAlive);
            if (RevokedNow() is not { } blocked) { return AncestryRefused("revoked", "the record of revoked sessions could not be read", ancestry); }
            if (blocked.Any(b => b.Session == session && (InChain(b.Pid, b.StartedAt) || b.Expired && Running(b.Pid, b.StartedAt)))
                || records.Any(r => r.Credential.Session == session && r.Credential.ExpiresAt <= now))
            { return AncestryRefused("revoked", $"session {session} was revoked, or its own credential expired, while this process runs", ancestry); }
            var mine = records.Where(r => r.Credential.Kind == "session" && r.Credential.Session == session).ToList();
            // A credential bound to this incarnation (its process, or the launcher or keeper it runs under) is the one it holds: same scope,
            // depth and expiry. Never a wider one.
            if (mine.FirstOrDefault(r => InChain(r.Credential.RootPid, r.Credential.RootStartUtc)) is { } held) { return new AgentAncestryDecision(held.Credential, false, null, null); }
            // A launch whose process the host has not bound yet: its token is about to answer; nothing replaces it meanwhile.
            if (mine.Any(r => r.Credential.RootPid == 0)) { return new AgentAncestryDecision(null, false, PendingRetryMs, null); }
            // A launched or adopted credential bound elsewhere ends only with its process or by a person, never by an attribution.
            if (mine.Any(r => r.Credential.LaunchId != AncestryLaunch))
            { return AncestryRefused("outside-session", "the session's own credential is bound to a process the caller does not run under", ancestry); }
            // A person's adoption waiting to be claimed sets the terms: its scope, for its process only.
            pending.RemoveAll(p => p.ExpiresAt <= now);
            var adoption = pending.FirstOrDefault(p => p.Session == session);
            if (adoption is not null && !InChain(adoption.RootPid, adoption.RootStartUtc))
            { return AncestryRefused("outside-session", "a person adopted another process of this session", ancestry); }
            if (records.Count(r => r.Credential.Session != session) >= MaxCredentials) { return AncestryRefused("store-unavailable", "too many live agent credentials", ancestry); }
            hash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var id = BlobFormat.Base64Url(RandomNumberGenerator.GetBytes(16));
            credential = adoption is null
                ? new AgentCredential(id, session, AncestryLaunch, process.Id, started, AgentProtocol.ScopeReadReplyLaunch, 0, [], now, now + TimeSpan.FromDays(DefaultDays))
                : new AgentCredential(id, session, AdoptedLaunch, adoption.RootPid, adoption.RootStartUtc, adoption.Scope, 0, [], now, now + TimeSpan.FromDays(DefaultDays));
            // Audited before it is saved or used: an interruption leaves at most a row for a record that never was.
            bool written;
            try { written = audited?.Invoke(credential) ?? true; } catch (Exception) { written = false; }
            if (!written) { return AncestryRefused("audit-unavailable", "the attribution could not be audited", ancestry); }
            // One credential per session: a resumed session's new process replaces the old incarnation's (§3.4). Saved first: a failed save changes nothing.
            var replaced = records.Where(r => r.Credential.Session == session).ToList();
            var next = records.Where(r => r.Credential.Session != session).Append(new Record(hash, credential)).ToList();
            try { Save(next); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { return AncestryRefused("store-unavailable", $"could not save ({e.GetType().Name})", ancestry); }
            records.Clear();
            records.AddRange(next);
            if (adoption is not null) { pending.Remove(adoption); }
            foreach (var r in replaced) { LetGo(r.Hash); log($"agent credentials: revoked {r.Credential.Id} for {PrincipalOf(r.Credential)}: {EndedCredentials.Replaced}"); }
            if (replaced.Count > 0) { Remember(replaced, EndedCredentials.Replaced); }
        }
        EnrollJob(hash, process.Id, started);
        log($"agent credentials: attributed session {session} (process {process.Id}) by ancestry as {credential.Scope}; credential {credential.Id}");
        return new AgentAncestryDecision(credential, true, null, null);
    }

    AgentAncestryDecision AncestryRefused(string code, string why, ProcessAncestry ancestry)
    {
        log($"agent credentials: refused tokenless agent.hello ({code}): {why}; caller chain {Chain(ancestry)}");
        return new AgentAncestryDecision(null, false, null, code);
    }

    // With the gate held. The live revoked incarnations, or null when the file exists and cannot be read (fails closed: no ancestry
    // attribution until it is fixed, as an unreadable credential store issues nothing).
    List<RevokedIncarnation>? RevokedNow()
    {
        if (!revokedRead)
        {
            revokedRead = true;
            revoked = [];
            var file = Path.Combine(Path.GetDirectoryName(path)!, RevokedFileName);
            if (File.Exists(file))
            {
                try
                {
                    var bytes = File.ReadAllBytes(file);
                    var saved = bytes.Length <= 256 * 1024 ? JsonSerializer.Deserialize<SavedRevoked>(bytes, Json) : null;
                    if (saved is not { Version: 1, Revoked.Length: <= MaxRevoked } || saved.Revoked.Any(r => r is null || !ValidSession(r.Session) || r.Pid <= 0))
                    { throw new JsonException("unsupported content"); }
                    revoked.AddRange(saved.Revoked);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
                {
                    revoked = null;
                    log($"agent credentials: could not read {RevokedFileName} ({e.GetType().Name}); no session is attributed by ancestry until it is fixed");
                }
            }
        }
        if (revoked is null) { return null; }
        // Ended incarnations are let go at most every half minute: each check reads a process.
        var at = time.GetUtcNow();
        if (at - revokedSwept < TimeSpan.FromSeconds(30)) { return revoked; }
        revokedSwept = at;
        if (revoked.RemoveAll(r => !rootAlive(r.Pid, r.StartedAt) && Gone(r.Pid, r.StartedAt)) > 0) { _ = SaveRevoked(); }
        return revoked;
    }

    DateTimeOffset revokedSwept = DateTimeOffset.MinValue;

    // Ended only when known to be gone: a process that cannot be read still holds its restriction.
    bool Running(int pid, DateTimeOffset at) => rootAlive(pid, at) || !Gone(pid, at);

    // With the gate held: a launched or adopted credential that expired while its process still runs is not re-issued by ancestry
    // (wider, or at all) until that process ends or a person adopts the session again. Returns the ones whose block is not saved:
    // they stay in the store, expired, so a restart cannot lose the restriction.
    List<Record> BlockExpired(IEnumerable<Record> gone)
    {
        var kept = new List<Record>();
        foreach (var g in gone.Where(r => r.Credential is { Kind: "session", RootPid: > 0 } c && c.LaunchId != AncestryLaunch && ValidSession(c.Session)
            && !Provisional(c.Session) && Running(c.RootPid, c.RootStartUtc)).GroupBy(r => r.Credential.Session))
        {
            if (RevokedNow() is null || BlockIncarnations(g.Key, g.Select(r => (r.Credential.RootPid, r.Credential.RootStartUtc)), expired: true).Error is not null)
            { kept.AddRange(g); }
        }
        return kept;
    }

    // With the gate held: a person's revoke stops ancestry from attributing these incarnations again.
    // Error is set when the block holds only until the host restarts; no live block is ever evicted.
    (bool Added, string? Error) BlockIncarnations(string session, IEnumerable<(int Pid, DateTimeOffset StartedAt)> processes, bool expired = false)
    {
        if (RevokedNow() is not { } blocked) { return (false, null); }
        var added = false;
        foreach (var (pid, at) in processes.Where(p => p.Pid > 0).Distinct())
        {
            if (blocked.Any(b => b.Session == session && b.Pid == pid && b.StartedAt == at)) { continue; }
            blocked.Add(new RevokedIncarnation(session, pid, at, expired));
            added = true;
        }
        if (!added && !revokedUnsaved) { return (false, null); }
        return (true, SaveRevoked() ? null : $"{RevokedFileName} could not be saved ({blocked.Count} live blocks, at most {MaxRevoked})");
    }

    // The person's revoke lifts when they adopt the session again.
    void Unblock(string session)
    {
        if (RevokedNow() is { } blocked && blocked.RemoveAll(b => b.Session == session) > 0) { _ = SaveRevoked(); }
    }

    // A block not yet saved is saved again at the next revoke, which reports it until it is.
    bool revokedUnsaved;

    bool SaveRevoked()
    {
        revokedUnsaved = true;
        if (revoked!.Count > MaxRevoked) { return false; }
        var file = Path.Combine(Path.GetDirectoryName(path)!, RevokedFileName);
        try
        {
            File.WriteAllBytes(file + ".tmp", JsonSerializer.SerializeToUtf8Bytes(new SavedRevoked(1, [.. revoked!]), Json));
            File.Move(file + ".tmp", file, overwrite: true);
            revokedUnsaved = false;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"agent credentials: could not save {RevokedFileName} ({e.GetType().Name}); the revocation holds for this run only");
            return false;
        }
    }
}
