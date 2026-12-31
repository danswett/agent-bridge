using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

// What a credential is bound to (design/agent-principals.md §3.3). Id names the grant in logs and
// audit and is never the secret.
public sealed record ScriptInfo(string Name, string Scope, DateTimeOffset ExpiresAt, int Live, bool FleetLaunch, DateTimeOffset? LastUse = null);

public sealed record AgentCredential(string Id, string Session, string LaunchId, int RootPid, DateTimeOffset RootStartUtc,
    string Scope, int Depth, string[] Chain, DateTimeOffset IssuedAt, DateTimeOffset ExpiresAt,
    string Kind = "session", string? Principal = null)
{
    public bool FleetLaunch { get; init; }
    // Set only by scripts add --task: the scheduled task (and its files) this credential answers from.
    public ScriptTaskBinding? ScheduledTask { get; init; }
    // Record construction only; minting and persisting a script token are separate operations.
    public static AgentCredential Script(string id, string machine, string name, DateTimeOffset issuedAt, TimeSpan? lifetime = null)
    {
        var credential = new AgentCredential(id, "", "", 0, default, AgentProtocol.ScopeReadReply, 0, [], issuedAt,
            issuedAt + (lifetime ?? TimeSpan.FromDays(AgentCredentials.DefaultScriptDays)), "script", $"script:{machine}/{name}");
        if (string.IsNullOrEmpty(id) || !AgentCredentials.ValidScript(credential, machine)) { throw new ArgumentException("invalid script credential record"); }
        return credential;
    }
}

public sealed record AgentHelloDecision(AgentCredential? Accepted, string? Refusal)
{
    public static AgentHelloDecision Refused(string why) => new(null, why);
}

// An adoption waiting for its session to ask (§3.5). No secret: the token is minted when it is claimed.
public sealed record AgentAdoption(string Session, int RootPid, DateTimeOffset RootStartUtc, string Scope, DateTimeOffset ExpiresAt);

public sealed record AgentClaimDecision(string? Token, AgentCredential? Credential, string? Refusal)
{
    public static AgentClaimDecision Refused(string why) => new(null, null, why);
}

// The credentials the host has issued to agent sessions on this machine, and who may present one
// (§3.3, §3.4). Only SHA-256(token) is stored, so the file holds nothing that authenticates, and
// a host restart doesn't strip a running session of its credential. The store fails closed: a file
// that exists and can't be read is not an empty store (unreadable is not absence), so nothing is
// accepted or issued until the owner deletes it.
//
// A token is accepted only from a process inside the session it was issued to: the credential's
// bound process (id and start time) must be among the caller's ancestors, with the ancestry read
// in full. AGENT_BRIDGE_SESSION is never consulted: any process of the user can set it. This is a
// safety rail, not a boundary: a same-user process that spoofs its parent or joins the session's
// Job object gets through (§3.4, "The residuals"). What it stops is a token pasted into another
// session, or used by a helper that didn't try.
public sealed partial class AgentCredentials : AgentBridge.Host.Delivery.ILaunchCredentials
{
    public const string FileName = "agent-credentials.json";
    public const int MaxCredentials = 1024;
    public const int DefaultDays = 7;
    public const int DefaultScriptDays = 30;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8,
        WriteIndented = true,
    };

    // A start time read from two sources of the same process can differ by a rounding.
    static readonly TimeSpan StartSlack = SessionProcess.StartSlack;

    readonly object gate = new();
    readonly string path;
    readonly string machine;
    readonly TimeProvider time;
    readonly Action<string> log;
    readonly List<Record> records = [];
    readonly Dictionary<string, string> scriptNames = new(StringComparer.Ordinal);
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<IProtocolChannel, Connection> connections = new();
    string? problem;

    sealed record Record(string Hash, AgentCredential Credential);
    sealed record Saved(int Version, Record[] Records);
    readonly Func<int, DateTimeOffset, bool> rootAlive;

    sealed record Connection(string CredentialId, string Principal, bool Script);

    readonly IScriptTaskReader? tasks;
    readonly Func<int, ProcessAncestry> reread;
    readonly ISessionJobs? jobs;
    readonly Func<int, DateTimeOffset, bool>? rootGone;
    readonly EndedCredentials ended;

    public AgentCredentials(string folder, string machine, TimeProvider? time = null, Action<string>? log = null, Func<int, DateTimeOffset, bool>? rootAlive = null, IScriptTaskReader? tasks = null,
        Func<int, ProcessAncestry>? reread = null, ISessionJobs? jobs = null, Func<int, DateTimeOffset, bool>? rootGone = null,
        Func<int?>? renewalDays = null)
    {
        this.tasks = tasks;
        this.reread = reread ?? ProcessChain.Read;
        this.jobs = jobs;
        this.rootGone = rootGone;
        this.renewalDays = renewalDays;
        ended = new EndedCredentials(folder, log ?? (_ => { }));
        LaunchGate = new AgentLaunchGate(folder);
        FleetGrant = new FleetLaunchGrant(folder, new ProfileDisk(folder, log: log));
        this.rootAlive = rootAlive ?? ((_, _) => true);
        path = Path.Combine(folder, FileName);
        this.machine = machine;
        this.time = time ?? TimeProvider.System;
        this.log = log ?? (_ => { });
        Load();
        // H2 (Eng's hold condition 2): an unnamed headless token's launch did not survive the old host (its pending start is gone), so nothing
        // can name it; it is dropped now rather than held for the rest of its commit window.
        if (problem is null) { lock (gate) { Remove(r => r.Credential.Kind == "session" && Provisional(r.Credential.Session), "its headless launch did not survive a host restart"); } }
        ReenrollLive();
    }

    // After a host restart the sessions that are still running have lost their jobs (a job has no name and no handle left): each live root is
    // enrolled again, so what it starts from now on is a member. Best effort, and never for a root that has gone.
    void ReenrollLive()
    {
        if (jobs is null) { return; }
        foreach (var r in records.Where(r => r.Credential.Kind == "session" && r.Credential.RootPid > 0).ToArray())
        {
            if (!this.rootAlive(r.Credential.RootPid, r.Credential.RootStartUtc)) { continue; }
            try { jobs.Enroll(r.Hash, r.Credential.RootPid, r.Credential.RootStartUtc); }
            catch (Exception e) { log($"agent credentials: no session job was made ({e.GetType().Name}); the ancestor rule alone applies to a session that was running"); }
        }
    }

    public string? Problem { get { lock (gate) { return problem; } } }

    internal AgentLaunchGate LaunchGate { get; }
    internal FleetLaunchGrant FleetGrant { get; }
    internal bool IsScriptConnection(IProtocolChannel channel) => connections.TryGetValue(channel, out var c) && c.Script;

    // When each script last authenticated, since this host started (not stored: the list says so, never claims more).
    readonly Dictionary<string, DateTimeOffset> lastUse = [];
    public int Count { get { lock (gate) { return records.Count; } } }

    internal bool IsCredentialed(IProtocolChannel channel) => connections.TryGetValue(channel, out _);

    internal string? ScriptPrincipal(IProtocolChannel channel) =>
        connections.TryGetValue(channel, out var c) && c.Script ? c.Principal : null;

    internal static string ScriptOperation(string op) =>
        op is AgentProtocol.Hello or Fleet.FleetList.Op or Fleet.FleetList.FindOp or Lite.LiteAgentSend.Op or LaunchProtocol.Launch
            ? op : "script.operation";

    internal string? ScriptPrincipal(string? token)
    {
        if (token is not { Length: AgentProtocol.TokenLength } || !token.StartsWith(AgentProtocol.TokenPrefix, StringComparison.Ordinal)) { return null; }
        var hash = Convert.FromHexString(Hash(token));
        lock (gate)
        {
            string? principal = null;
            foreach (var record in records)
            {
                if (record.Credential.Kind == "script"
                    && CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(record.Hash)))
                { principal = record.Credential.Principal; }
            }
            foreach (var entry in scriptNames)
            {
                if (CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(entry.Key))) { principal = entry.Value; }
            }
            return principal;
        }
    }

    // Audit-only attribution survives removal, bounded to the most recently remembered hashes.
    // It never participates in authentication, including when a foreign store fails closed.
    void RememberScript(Record record)
    {
        if (!scriptNames.ContainsKey(record.Hash) && scriptNames.Count >= MaxCredentials) { scriptNames.Remove(scriptNames.Keys.First()); }
        scriptNames[record.Hash] = record.Credential.Principal!;
    }

    // The launch id an adopted session's credential carries: it was not launched by the host.
    public const string AdoptedLaunch = "adopted";
    public const int MaxPending = 64;

    readonly List<AgentAdoption> pending = [];

    // A person's yes for one session (§3.5). Nothing is issued yet: the session has to ask
    // (Claim), from inside itself, so the token goes to it and to nothing else. Held in memory:
    // a host restart lapses it, which is the safe way to lose one.
    public AgentAdoption Adopt(string session, int rootPid, DateTimeOffset rootStartUtc, string scope, bool preserveExisting = false)
    {
        if (!AgentProtocol.AdoptableScopes.Contains(scope, StringComparer.Ordinal)) { throw new ArgumentException($"a session can be adopted as {string.Join(" or ", AgentProtocol.AdoptableScopes)}, not '{scope}'", nameof(scope)); }
        if (!ValidSession(session)) { throw new ArgumentException("an adoption is for a session id", nameof(session)); }
        var now = time.GetUtcNow();
        var adoption = new AgentAdoption(session, rootPid, rootStartUtc, scope, now + TimeSpan.FromMinutes(AgentProtocol.AdoptionMinutes));
        lock (gate)
        {
            if (problem is not null) { throw new InvalidOperationException($"agent credentials are unavailable: {problem}"); }
            if (records.Any(r => r.Credential.Session == session && r.Credential.LaunchId is not (AdoptedLaunch or AncestryLaunch)))
            {
                throw new InvalidOperationException("this session was launched with its own credential; adoption is only for sessions the host did not launch");
            }
            if (preserveExisting)
            {
                var waiting = pending.FirstOrDefault(p => p.Session == session && p.RootPid == rootPid && p.RootStartUtc == rootStartUtc
                    && p.Scope == scope && p.ExpiresAt > now);
                if (waiting is not null) { return waiting; }
                var issued = records.Select(r => r.Credential).FirstOrDefault(c => c.Kind == "session" && c.Session == session
                    && c.LaunchId == AdoptedLaunch && c.RootPid == rootPid && c.RootStartUtc == rootStartUtc && c.Scope == scope && c.ExpiresAt > now);
                if (issued is not null && rootAlive(rootPid, rootStartUtc))
                { return new(session, rootPid, rootStartUtc, scope, issued.ExpiresAt); }
            }
            pending.RemoveAll(p => p.ExpiresAt <= now || p.Session == session);
            Unblock(session);
            if (pending.Count >= MaxPending) { throw new InvalidOperationException("too many adoptions waiting"); }
            // A new yes replaces the old one now, not when the session next asks: the earlier
            // credential (maybe a wider scope) and its open connections end here.
            Remove(r => r.Credential.Session == session, EndedCredentials.AdoptedAgain);
            pending.Add(adoption);
        }
        log($"agent credentials: session {session} adopted by a person at this machine as {scope}; waiting for it to ask (until {adoption.ExpiresAt:O})");
        return adoption;
    }

    // agent.credential: issues the credential an adoption waits to give, once, to a caller whose
    // ancestry was read in full and includes the adopted session's process (id and start time).
    // AGENT_BRIDGE_SESSION never counts. Exactly one adoption must cover the caller.
    public AgentClaimDecision Claim(ProcessAncestry ancestry)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            if (problem is not null) { return AgentClaimDecision.Refused($"the credential store is unavailable: {problem}"); }
            pending.RemoveAll(p => p.ExpiresAt <= now);
            if (!ancestry.Complete) { return Declined("the caller's ancestry could only be read in part"); }
            var covering = pending.Where(p => ancestry.Processes.Any(a => a.Id == p.RootPid && a.StartedAt is { } s && (s - p.RootStartUtc).Duration() <= StartSlack)).ToList();
            if (covering.Count == 0) { return Declined("no adopted session covers this caller"); }
            if (covering.Count > 1) { return Declined("more than one adopted session covers this caller"); }
            var adoption = covering[0];
            if (!rootAlive(adoption.RootPid, adoption.RootStartUtc))
            {
                pending.Remove(adoption);
                return Declined("the adopted session's process has ended");
            }
            string token;
            try { token = Mint(adoption.Session, AdoptedLaunch, adoption.RootPid, adoption.RootStartUtc, adoption.Scope, depth: 0); }
            catch (InvalidOperationException e) { return Declined(e.Message); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                records.RemoveAll(r => r.Credential.Session == adoption.Session);
                pending.Remove(adoption);
                Fault("could not save an adopted credential");
                return Declined("the credential store is unavailable");
            }
            pending.Remove(adoption);
            if (problem is not null) { return AgentClaimDecision.Refused($"the credential store is unavailable: {problem}"); }
            var issued = records.First(r => r.Credential.Session == adoption.Session).Credential;
            log($"agent credentials: issued credential {issued.Id} to adopted session {adoption.Session} as {adoption.Scope}");
            return new AgentClaimDecision(token, issued, null);
        }
    }

    AgentClaimDecision Declined(string why)
    {
        log($"agent credentials: refused agent.credential: {why}");
        return AgentClaimDecision.Refused(why);
    }

    // The person withdraws an adoption or the credential it gave. True when anything was there.
    // Its process (live, if the host has one) and any its credential was bound to are no longer attributed by ancestry (#7427).
    public bool Revoke(string session, string why, SessionProcess? live = null)
    {
        lock (gate)
        {
            var waiting = pending.RemoveAll(p => p.Session == session) > 0;
            if (waiting) { log($"agent credentials: adoption of session {session} withdrawn: {why}"); }
            var bound = records.Where(r => r.Credential.Kind == "session" && r.Credential.Session == session).Select(r => (r.Credential.RootPid, r.Credential.RootStartUtc));
            var (_, unsaved) = BlockIncarnations(session, live is { Id: > 0, StartedAt: { } at } ? bound.Append((live.Id, at)).ToArray() : bound.ToArray());
            var removed = Remove(r => r.Credential.Kind == "session" && r.Credential.Session == session, why);
            // The credential is gone and this run blocks the process, but a restart would attribute it again: say so.
            if (unsaved is not null) { throw new InvalidOperationException($"the revocation holds only until the host restarts: {unsaved}"); }
            return removed || waiting;
        }
    }

    // Issues a credential for the process a launch started and returns the token, which is shown
    // once: the caller puts it in the child's environment and keeps nothing of it.
    public string Mint(string session, string launchId, int rootPid, DateTimeOffset rootStartUtc, string scope, int depth = 1, string[]? chain = null, TimeSpan? lifetime = null)
    {
        if (!AgentProtocol.Scopes.Contains(scope, StringComparer.Ordinal)) { throw new ArgumentException($"unknown agent scope '{scope}'", nameof(scope)); }
        if (!ValidSession(session)) { throw new ArgumentException("an agent credential is bound to a session id", nameof(session)); }
        var token = AgentProtocol.TokenPrefix + BlobFormat.Base64Url(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        var credential = new AgentCredential(BlobFormat.Base64Url(RandomNumberGenerator.GetBytes(16)), session, launchId, rootPid, rootStartUtc, scope,
            depth, chain ?? [], now, now + (lifetime ?? TimeSpan.FromDays(DefaultDays)));
        lock (gate)
        {
            if (problem is not null) { throw new InvalidOperationException($"agent credentials are unavailable: {problem}"); }
            Prune(now);
            RevokeEnded(rootAlive);
            if (records.Count >= MaxCredentials) { throw new InvalidOperationException("too many live agent credentials"); }
            // One credential per session: a resume or a relaunch gets a new one and the old one is dead (§3.4).
            var replaced = records.Where(r => r.Credential.Session == session).ToList();
            foreach (var r in replaced) { LetGo(r.Hash); log($"agent credentials: revoked {r.Credential.Id} for {PrincipalOf(r.Credential)}: {EndedCredentials.Replaced}"); }
            records.RemoveAll(r => r.Credential.Session == session);
            records.Add(new Record(Hash(token), credential));
            Save();
            if (replaced.Count > 0) { Remember(replaced, EndedCredentials.Replaced); }
        }
        return token;
    }

    // A launch's token is issued before its process exists, so it is bound to none and answers to
    // nobody until Bind. Launched agents may read only: the agents policy (§5.1) widens that later.
    public string? Prepare(string session, string launchId, int depth = 1) => Mint(session, launchId, 0, default, AgentProtocol.ScopeRead, depth);
    // read+reply+launch for a person's launch that ticked May start agents (#2777); LaunchService asks only after the machine switch and the person's tick.
    public string? PrepareScoped(string session, string launchId, string scope) =>
        scope == AgentProtocol.ScopeReadReplyLaunch ? Mint(session, launchId, 0, default, scope, depth: 0) : throw new ArgumentException("the only scope a launch can ask for is read+reply+launch", nameof(scope));
    public string PrepareFleet(string session, string launchId) => Mint(session, launchId, 0, default, AgentProtocol.ScopeReadReply, depth: 1);

    // Called only by the person-authorized management path, never a remote/agent operation.
    // No token is returned. Both hashes stand until a successful fleet read retires the old one.
    public (AgentCredential Credential, string Path) MintScript(string name, TimeSpan? lifetime = null, string? task = null, IReadOnlyList<string>? files = null,
        IReadOnlyList<string>? shown = null)
    {
        var now = time.GetUtcNow();
        var credential = AgentCredential.Script(BlobFormat.Base64Url(RandomNumberGenerator.GetBytes(16)), machine, name, now, lifetime);
        if (task is not null)
        {
            var binding = ScriptTaskBinding.Pin(task, files ?? [], tasks ?? throw new InvalidOperationException("refused: this host cannot check scheduled tasks"));
            // The app's press shows the person the files the token can reach; what the host reads and pins now must be exactly those (null: a caller that showed nothing, as the CLI).
            if (shown is not null && !binding.Files.Select(f => f.Path).SequenceEqual(shown, StringComparer.OrdinalIgnoreCase))
            { throw new InvalidOperationException("refused: the files this task pins differ from what was shown; nothing was minted"); }
            credential = credential with { ScheduledTask = binding };
        }
        lock (gate)
        {
            if (problem is not null) { throw new InvalidOperationException("agent credentials are unavailable"); }
            BumpGeneration(name);
            log($"agent credentials: issuing script credential {credential.Id} for {credential.Principal}");
            Prune(now);
            if (problem is not null) { throw new InvalidOperationException("agent credentials are unavailable"); }
            if (records.Count >= MaxCredentials) { throw new InvalidOperationException("too many live agent credentials"); }
            if (records.Count(r => r.Credential.Kind == "script" && r.Credential.Principal == credential.Principal) >= 2)
            {
                throw new InvalidOperationException("two script credentials are already live for this name; revoke before minting another");
            }
            var folder = PrivateFolder.Ensure(Path.Combine(Path.GetDirectoryName(path)!, "script-credentials"),
                "the script credential folder", "no script credential is issued");
            // Hashing the validated principal also keeps case-distinct names distinct on Windows.
            var final = Path.Combine(folder, Hash(credential.Principal!) + ".key");
            var temp = Path.Combine(folder, $"{Guid.NewGuid():N}.tmp");
            var clear = System.Text.Encoding.ASCII.GetBytes(AgentProtocol.TokenPrefix + BlobFormat.Base64Url(RandomNumberGenerator.GetBytes(32)));
            try
            {
                using (var file = PrivateFolder.CreateNew(temp))
                {
                    file.Write(OperatingSystem.IsWindows() ? ProtectScript(clear) : clear);
                    file.Flush(true);
                }
                records.Add(new Record(Convert.ToHexString(SHA256.HashData(clear)), credential));
                // Commit the hash first: a crash can leave an unused hash, never a usable file
                // without its hash. The existing file is untouched until the atomic replacement.
                Save();
                File.Move(temp, final, overwrite: true);
                RememberScript(records.Single(r => r.Credential.Id == credential.Id));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
            {
                if (records.RemoveAll(r => r.Credential.Id == credential.Id) > 0)
                {
                    try { Save(); }
                    catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { Fault("could not roll back script credential issuance"); }
                }
                log("agent credentials: script credential issuance failed; the previous script file was not replaced");
                throw new InvalidOperationException("could not store the script credential; no new credential was issued");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(clear);
                try { File.Delete(temp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Fault("could not remove the protected script credential temporary file"); }
            }
            return (credential, final);
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    static byte[] ProtectScript(byte[] clear) => ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser);

    public void Bind(string launchId, int processId, DateTimeOffset startedAt)
    {
        string key;
        lock (gate)
        {
            var i = records.FindIndex(r => r.Credential.Kind == "session" && r.Credential.LaunchId == launchId && r.Credential.RootPid == 0);
            if (i < 0) { return; }
            records[i] = records[i] with { Credential = records[i].Credential with { RootPid = processId, RootStartUtc = startedAt } };
            key = records[i].Hash;
            try { Save(); }
            catch (IOException e) { Fault($"could not save: {e.Message}"); }
            catch (UnauthorizedAccessException e) { Fault($"could not save: {e.Message}"); }
        }
        EnrollJob(key, processId, startedAt);
    }

    // The session job (§3.4): best effort and outside the gate. A launch that gets none is still bound, and the ancestor rule alone applies.
    void EnrollJob(string key, int processId, DateTimeOffset startedAt)
    {
        if (jobs is null) { return; }
        try { jobs.Enroll(key, processId, startedAt); }
        catch (Exception e) { log($"agent credentials: no session job was made ({e.GetType().Name}); the ancestor rule alone applies to this session"); return; }
        // Revoked or replaced while the job was being made: its Release found nothing, so this job would be held for a credential that is gone.
        bool stale;
        lock (gate) { stale = !records.Any(r => r.Hash == key); }
        if (stale) { LetGo(key); }
    }

    public void Abandon(string launchId)
    {
        lock (gate) { Remove(r => r.Credential.Kind == "session" && r.Credential.LaunchId == launchId && r.Credential.RootPid == 0, "its launch did not start"); }
    }

    // H2 (Eng ruling, Dec 14): a headless launch's token, issued before Copilot chooses its session's id. One per launch (launchId), under the
    // launch's provisional session ("h" + its key, never a session id an agent gives), with a short life to commit (HeadlessCommit). It is bound
    // to the keeper's pid and start at spawn (Bind), so it is useless from any process outside the keeper's tree, and it answers nothing until
    // the keeper names its session (Check refuses a provisional session).
    public static readonly TimeSpan HeadlessCommit = TimeSpan.FromSeconds(120);

    public string? PrepareHeadless(string provisional, string launchId, int depth) =>
        Provisional(provisional) ? Mint(provisional, launchId, 0, default, AgentProtocol.ScopeRead, depth, lifetime: HeadlessCommit)
        : throw new ArgumentException("a headless credential's provisional session is \"h\" and 32 hex digits", nameof(provisional));

    internal static bool Provisional(string session) => session is { Length: 33 } && session[0] == 'h' && session.AsSpan(1).ContainsAnyExcept("0123456789abcdef") is false;

    // On keeper.session commit: names the session once, in one save, and gives the token a session credential's life. One credential per
    // session: any other of it is revoked, as a relaunch's is. False when there is no provisional token to name (never issued, expired, or
    // named already: a second naming is never a rename). Atomic (Eng's H2 hold condition 2): the named store is written first, and only once
    // it is on disk do the records change and the replaced credential's job let go; a failed save changes nothing and throws.
    public bool NameLaunched(string provisional, string session)
    {
        if (!ValidSession(session) || Provisional(session)) { return false; }
        lock (gate)
        {
            // Thrown, not false: the caller retries a store that cannot be written, and false means only that there is no token to name.
            if (problem is not null) { throw new InvalidOperationException($"agent credentials are unavailable: {problem}"); }
            var now = time.GetUtcNow();
            // Bound to its keeper (at spawn) only: a token bound to nothing (a replayed launch's, prepared before it answered with the session
            // its first keeper named) is never named, so it cannot revoke that session's live, keeper-bound credential.
            bool Unnamed(Record r) => r.Credential.Kind == "session" && r.Credential.Session == provisional && r.Credential.ExpiresAt > now && r.Credential.RootPid != 0;
            if (records.FindIndex(Unnamed) < 0) { return false; }
            var replaced = records.Where(r => r.Credential.Session == session).ToList();
            var next = records.Where(r => r.Credential.Session != session).ToList();
            var i = next.FindIndex(Unnamed);
            next[i] = next[i] with { Credential = next[i].Credential with { Session = session, ExpiresAt = now + TimeSpan.FromDays(DefaultDays) } };
            Save(next);
            records.Clear();
            records.AddRange(next);
            foreach (var r in replaced) { LetGo(r.Hash); log($"agent credentials: revoked {r.Credential.Id} for {PrincipalOf(r.Credential)}: {EndedCredentials.Replaced}"); }
            if (replaced.Count > 0) { Remember(replaced, EndedCredentials.Replaced); }
        }
        return true;
    }

    public void AbandonUnnamed(string provisional)
    {
        lock (gate) { Remove(r => r.Credential.Kind == "session" && r.Credential.Session == provisional, "its headless launch named no session"); }
    }

    // A keeper that named a second, different session (keeper.session refused "session-named"): its launch's credential is revoked.
    public void RevokeLaunch(string launchId) => RevokeLaunch(launchId, "its keeper named another session");

    public void RevokeLaunch(string launchId, string why)
    {
        lock (gate) { Remove(r => r.Credential.Kind == "session" && r.Credential.LaunchId == launchId, why); }
    }

    // Whether this script credential may be used from this ancestry: not inside an agent session, and, for a task-bound one, only from a running instance of its
    // unchanged admin-locked task. The one rule agent.hello and scripts.admit (the scheduled-task launcher, #3305 S1a) both apply.
    AgentHelloDecision ScriptDecision(AgentCredential match, ProcessAncestry ancestry, bool agentCaller)
    {
        // A bound credential's chain is read again now, for the same caller process: the
        // connect-time chain is a moment the caller chose, and a parent it has ended since
        // may by now be the task's engine under the same pid.
        var fresh = match.ScheduledTask is null || tasks is null ? ancestry
            : ancestry.Processes is [{ Id: > 0, StartedAt: { } at } self, ..]
                && reread(self.Id) is { Processes: [var again, ..] } current && again.Id == self.Id && again.StartedAt == at ? current : null;
        if (fresh is null) { return Outside(match, "the script caller could not be read again at hello", ancestry); }
        lock (gate)
        {
            var agents = records.Where(r => r.Credential.Kind == "session" && r.Credential.RootPid > 0)
                .Select(r => new KnownProcess(r.Credential.RootPid, r.Credential.RootStartUtc, "a credentialed session"))
                .Concat(pending.Select(p => new KnownProcess(p.RootPid, p.RootStartUtc, "an adopted session"))).ToArray();
            if (agentCaller || AgentAncestry.Find(ancestry.Processes, agents) is not null || AgentAncestry.Find(fresh.Processes, agents) is not null)
            { return Outside(match, "a script credential cannot be used inside an agent session", ancestry); }
        }
        // Outside the gate (a bound one reads the Scheduler and ACLs); unbound needs the whole chain read.
        var why = match.ScheduledTask is { } binding ? binding.Refusal(fresh, tasks)
            : !ancestry.Complete || ancestry.Processes.Count == 0 || ancestry.Processes.Any(ScriptTaskBinding.Unread)
            ? "the script caller's ancestry could not be traced in full" : null;
        if (why is not null) { return Outside(match, why, ancestry); }
        return IsLive(match) ? new AgentHelloDecision(match, null) : Refused("no live credential matches that token");
    }

    // The launcher asks to be admitted by name (no token): the newest live task-bound credential of that name is judged by the same rule as hello.
    internal AgentHelloDecision AdmitScript(string name, ProcessAncestry ancestry)
    {
        if (!ValidScriptPart(name)) { return Refused("invalid script name"); }
        var principal = $"script:{machine}/{name}";
        var now = time.GetUtcNow();
        AgentCredential? match;
        lock (gate)
        {
            if (problem is not null) { return Refused($"the credential store is unavailable: {problem}"); }
            match = records.Where(r => r.Credential.Kind == "script" && r.Credential.Principal == principal && r.Credential.ExpiresAt > now).Select(r => r.Credential).LastOrDefault();
        }
        return match?.ScheduledTask is null ? Refused("no live task-bound script credential of that name") : ScriptDecision(match, ancestry, agentCaller: false);
    }

    // Whether this ancestry may hold this token. Every refusal says why, for the log.
    public AgentHelloDecision Check(string? token, ProcessAncestry ancestry, bool agentCaller = false)
    {
        var presented = token is { Length: AgentProtocol.TokenLength } && token.StartsWith(AgentProtocol.TokenPrefix, StringComparison.Ordinal) ? Hash(token) : null;
        var now = time.GetUtcNow();
        AgentCredential? match = null;
        string? matchKey = null;
        lock (gate)
        {
            if (problem is not null) { return Refused($"the credential store is unavailable: {problem}"); }
            // Compares every record, so how long the answer takes doesn't say which one matched.
            foreach (var r in records)
            {
                if (presented is not null && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(r.Hash), Convert.FromHexString(presented))) { match = r.Credential; matchKey = r.Hash; }
            }
            if (match is not null && match.ExpiresAt <= now)
            {
                Remove(r => r.Credential.Id == match.Id, EndedCredentials.Expired);
                match = null;
            }
        }
        if (match is null) { return Unmatched(presented, ancestry); }
        if (match.Kind == "script") { return ScriptDecision(match, ancestry, agentCaller); }
        // H2: a headless launch's token answers nothing until its keeper names the session.
        if (Provisional(match.Session)) { return Outside(match, "its headless session is not named yet", ancestry); }
        if (NotInside(match, matchKey!, ancestry) is { } outside) { return Outside(match, outside, ancestry); }
        // The ancestry was read when the pipe connected; the session may have ended since.
        if (!rootAlive(match.RootPid, match.RootStartUtc))
        {
            // A process that only could not be read is refused too, but its credential is not thrown away.
            if (!Gone(match.RootPid, match.RootStartUtc)) { return Outside(match, "the session's process could not be read", ancestry); }
            lock (gate) { Remove(r => r.Credential.Id == match.Id, EndedCredentials.ProcessEnded); }
            return Outside(match, "the session's process has ended", ancestry);
        }
        return new AgentHelloDecision(match, null);
    }

    // Why this caller is not inside the credential's session, or null when it is: the binding rule agent.hello and agent.renew both apply.
    // Changes nothing.
    string? NotInside(AgentCredential match, string key, ProcessAncestry ancestry)
    {
        if (match.RootPid <= 0) { return "its launch has not started"; }
        if (!ancestry.Complete) { return "the caller's ancestry could only be read in part"; }
        var bound = ancestry.Processes.FirstOrDefault(p => p.Id == match.RootPid);
        // A caller whose parent chain no longer reaches the root (a shell whose parent exited) can still be inside the session: it is a member
        // of the job the host made for this launch. Any other caller is refused exactly as before.
        if (bound is null) { return InSessionJob(key, match, ancestry) ? null : "the session's process isn't among the caller's ancestors"; }
        // Both sides must say when it started: an id alone could be a later process given the same one.
        return bound.StartedAt is { } started && (started - match.RootStartUtc).Duration() <= StartSlack
            ? null : "the process with the session's id is not the one that started it";
    }

    // Whether the caller (the first process of its ancestry, by pid and start time) is in this credential's own session job, which is
    // believed only if the recorded root is in it too. Unreadable, absent or failing is "no": the ancestor rule is the only way in then.
    bool InSessionJob(string key, AgentCredential match, ProcessAncestry ancestry)
    {
        if (jobs is null || ancestry.Processes is not [{ Id: > 0, StartedAt: { } at } caller, ..]) { return false; }
        try { return jobs.Contains(key, match.RootPid, match.RootStartUtc, caller.Id, at); }
        catch (Exception e)
        {
            log($"agent credentials: the session job could not be read ({e.GetType().Name}); the ancestor rule alone applies");
            return false;
        }
    }

    // Whether the process with this id is still the one that started at that time.
    public static bool SameProcessAlive(int pid, DateTimeOffset startedUtc)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited && (new DateTimeOffset(p.StartTime.ToUniversalTime()) - startedUtc).Duration() <= StartSlack;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    // Whether that process is known to have ended: no process has the id, it has exited, or a later one was given the id.
    // One that cannot be read is not known to be gone.
    public static bool ProcessGone(int pid, DateTimeOffset startedUtc)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return p.HasExited || (new DateTimeOffset(p.StartTime.ToUniversalTime()) - startedUtc).Duration() > StartSlack;
        }
        catch (ArgumentException) { return true; }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    bool Gone(int pid, DateTimeOffset startedUtc) => rootGone?.Invoke(pid, startedUtc) ?? true;

    // No record holds this hash. The caller is told that and nothing else, whatever is known; how a record that held it
    // ended goes to the host log alone.
    AgentHelloDecision Unmatched(string? presented, ProcessAncestry ancestry)
    {
        const string none = "no live credential matches that token";
        EndedCredentials.Entry? was;
        lock (gate) { was = presented is null ? null : ended.Find(presented); }
        var known = was is null ? "" : $"; {EndedCredentials.Describe(was)}; credential {was.Id}; principal {was.Principal}";
        log($"agent credentials: refused agent.hello: {none}{known}; caller chain {Chain(ancestry)}");
        return AgentHelloDecision.Refused(none);
    }

    AgentHelloDecision Outside(AgentCredential credential, string why, ProcessAncestry ancestry)
    {
        var unverifiedCaller = why == "the session's process isn't among the caller's ancestors";
        var refusal = unverifiedCaller
            ? "callerOutsideSession: the session's process is absent from the caller's ancestry and membership in its session Job could not be verified; a matching token alone does not identify the caller"
            : $"credential presented from outside its session: {why}";
        log($"agent credentials: credential presented from outside its session ({(unverifiedCaller ? refusal : why)}); credential {credential.Id}; principal {PrincipalOf(credential)}; caller chain {Chain(ancestry)}");
        return AgentHelloDecision.Refused(refusal);
    }

    // The caller's chain for the log: pids and image file names only (letters, digits and . _ - +, at most 40), never a command line, a
    // path, an argument or a token; at most 12 processes.
    static string Chain(ProcessAncestry ancestry)
    {
        // Cut at either separator by hand: Path.GetFileName only knows the running OS's, and an image path is whatever the peer's OS wrote.
        static string File(string image) => image[(image.LastIndexOfAny(['\\', '/']) + 1)..];
        static string Name(string? image) => image is null ? "?" : new string([.. File(image).Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or '+').Take(40)]) is { Length: > 0 } n ? n : "?";
        return string.Join(" <- ", ancestry.Processes.Take(12).Select(p => $"{p.Id} {Name(p.Image)}")) + (ancestry.Processes.Count > 12 ? " <- ..." : "") + (ancestry.Complete ? "" : " (partial)");
    }

    AgentHelloDecision Refused(string why)
    {
        log($"agent credentials: refused agent.hello: {why}");
        return AgentHelloDecision.Refused(why);
    }

    // Opens the agent connection a successful hello grants: from now on this channel is the
    // principal, for as long as its credential stands.
    public AgentHelloResult Accept(IProtocolChannel channel, AgentCredential credential)
    {
        // A script connection cannot shed its scope limit by authenticating again.
        CheckScriptOperation(channel, AgentProtocol.Hello);
        var principal = PrincipalOf(credential);
        connections.AddOrUpdate(channel, new Connection(credential.Id, principal, credential.Kind == "script"));
        if (credential.Kind == "script") { lock (gate) { lastUse[principal] = time.GetUtcNow(); } }
        return new AgentHelloResult(principal, credential.Scope, credential.ExpiresAt);
    }

    // Keep the script restriction even after its record disappears: absence is never person authority.
    internal void CheckScriptOperation(IProtocolChannel channel, string op, Action<string>? refusalLog = null)
    {
        if (!connections.TryGetValue(channel, out var c) || !c.Script) { return; }
        var why = op is not (Fleet.FleetList.Op or Fleet.FleetList.FindOp or Lite.LiteAgentSend.Op)
            ? "script credentials have read+reply scope: only fleet.list, fleet.find and agent.send are allowed; a script cannot raise its own scope"
            : Of(channel) is null ? "the script credential is no longer live" : null;
        if (why is null) { return; }
        var line = $"refused {ScriptOperation(op)} from {c.Principal}: {why}";
        log($"agent credentials: {line}");
        refusalLog?.Invoke($"local pipe: {line}");
        throw new InvalidOperationException($"refused: {why}");
    }

    internal void CompleteFleetRead(AgentCredential caller, object result)
    {
        if (caller.Kind != "script") { return; }
        // Size the full pipe response with the longest request id before committing rotation.
        if (ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result }) > SecureChannel.MaxMessageBytes)
        {
            log($"agent credentials: refused fleet read from {PrincipalOf(caller)}: response too large");
            throw new InvalidOperationException("refused: fleet response too large");
        }
        lock (gate)
        {
            if (!IsLive(caller))
            {
                log($"agent credentials: refused fleet read from {PrincipalOf(caller)}: the credential is no longer live");
                throw new InvalidOperationException("refused: the script credential is no longer live");
            }
            // List order survives reload and distinguishes rotations minted at the same clock tick.
            var newest = records.Last(r => r.Credential.Kind == "script" && r.Credential.Principal == caller.Principal);
            if (newest.Credential.Id != caller.Id) { return; }
            Remove(r => r.Credential.Kind == "script" && r.Credential.Principal == caller.Principal && r.Credential.Id != caller.Id, EndedCredentials.Rotated);
            if (problem is not null) { throw new InvalidOperationException("refused: could not persist script credential rotation"); }
        }
    }

    public string PrincipalOf(AgentCredential credential) =>
        credential.Kind == "script"
            ? credential.Principal ?? throw new ArgumentException("script credential has no principal", nameof(credential))
            : SessionPrincipal(credential.Session);

    // #6894 P2b: this host's own caller (review-sweeper): agent:<machine>/<name>, depth 0, the launch scope. Made here and held only in
    // memory: it has no token, is never written to the file and never crosses the pipe or relay, so only this instance is live.
    // #10434: one per name. A single cached caller answered every name as the first one asked.
    readonly Dictionary<string, AgentCredential> hosts = new(StringComparer.Ordinal);
    public AgentCredential HostCaller(string name, string scope = AgentProtocol.ScopeReadReplyLaunch)
    {
        lock (gate)
        {
            if (hosts.TryGetValue(name, out var made))
            {
                return made.Scope == scope ? made : throw new InvalidOperationException($"host caller {name} was made with scope {made.Scope}");
            }
            return hosts[name] = new AgentCredential($"host-{name}", name, "host", Environment.ProcessId, default, scope, 0, [],
                time.GetUtcNow(), DateTimeOffset.MaxValue);
        }
    }

    internal string SessionPrincipal(string session) => AgentProtocol.Principal(machine, session);

    // The credential behind this channel's agent connection, or null when it has none or it has
    // been revoked or has expired since.
    public AgentCredential? Of(IProtocolChannel channel)
    {
        if (!connections.TryGetValue(channel, out var c)) { return null; }
        var now = time.GetUtcNow();
        AgentCredential? found;
        lock (gate) { found = problem is null ? records.Select(r => r.Credential).FirstOrDefault(x => x.Id == c.CredentialId && x.ExpiresAt > now) : null; }
        if (found is { Kind: "session" } && !rootAlive(found.RootPid, found.RootStartUtc))
        {
            if (Gone(found.RootPid, found.RootStartUtc)) { lock (gate) { Remove(r => r.Credential.Id == found.Id, EndedCredentials.ProcessEnded); } }
            return null;
        }
        return found;
    }

    // Whether this grant is still held, unexpired and its session process alive: the sender asks before it signs.
    public bool IsLive(AgentCredential credential)
    {
        var now = time.GetUtcNow();
        lock (gate)
        {
            // P2b: the host caller is live as this very instance only; an equal copy (what a pipe or relay caller could present) is not.
            if (hosts.TryGetValue(credential.Session, out var host) && ReferenceEquals(credential, host)) { return problem is null; }
            if (problem is not null || !records.Any(r => r.Credential.Id == credential.Id && r.Credential.ExpiresAt > now)) { return false; }
        }
        return credential.Kind == "script" || rootAlive(credential.RootPid, credential.RootStartUtc);
    }

    // #5551 S3 slot revalidation (LaunchSlotResponder): the record with exactly this id while held and unexpired; never a successor.
    internal AgentCredential? Held(string id)
    {
        var now = time.GetUtcNow();
        lock (gate) { return problem is null ? records.Select(r => r.Credential).FirstOrDefault(c => c.Id == id && c.ExpiresAt > now) : null; }
    }

    internal bool RootAlive(int pid, DateTimeOffset startedUtc) => rootAlive(pid, startedUtc);
    internal bool RootGone(int pid, DateTimeOffset startedUtc) => Gone(pid, startedUtc);

    public bool RevokeSession(string session, string why)
    {
        lock (gate) { return Remove(r => r.Credential.Kind == "session" && r.Credential.Session == session, why); }
    }

    public bool RevokeScript(string name)
    {
        if (!ValidScriptPart(name)) { throw new ArgumentException("invalid script name", nameof(name)); }
        var principal = $"script:{machine}/{name}";
        lock (gate)
        {
            if (problem is not null) { throw new InvalidOperationException("agent credentials are unavailable"); }
            BumpGeneration(name);
            var removed = Remove(r => r.Credential.Kind == "script" && r.Credential.Principal == principal, "revoked by a person at this machine");
            if (problem is not null) { throw new InvalidOperationException("could not save script revocation; the credential store is unavailable"); }
            return removed;
        }
    }

    // What the app lists for its Settings page: names and limits only, never a token, hash, path or credential id.
    public IReadOnlyList<ScriptInfo> ListScripts()
    {
        lock (gate)
        {
            var now = time.GetUtcNow();
            var prefix = $"script:{machine}/";
            return records.Where(r => r.Credential.Kind == "script" && r.Credential.ExpiresAt > now && r.Credential.Principal!.StartsWith(prefix, StringComparison.Ordinal))
                .GroupBy(r => r.Credential.Principal!)
                .Select(g => new ScriptInfo(g.Key[prefix.Length..], g.First().Credential.Scope, g.Max(r => r.Credential.ExpiresAt), g.Count(),
                    g.Any(r => r.Credential.FleetLaunch), lastUse.TryGetValue(g.Key, out var used) ? used : null))
                .OrderBy(i => i.Name, StringComparer.Ordinal).ToList();
        }
    }

    // A person's press needs a confirmation the host issued for exactly this action and script on this connection. Per script name the
    // host keeps a generation counter, moved on by every press attempt (right or wrong) and by every change to the script's
    // credentials: mint, revoke, rotation, expiry, tick and untick. At most ONE confirmation is outstanding for a name, bound to that
    // generation. The generation check is the one guard against a state that returns to an earlier one; nothing else drops a held
    // confirmation when the script changes. The value is derived from a random per-process salt and a fresh nonce, lives two
    // minutes on the monotonic clock (a wall-clock step cannot stretch it), and is used up atomically under the store's lock
    // (#3883 receipts 7099362785 and 7101860025).
    public static readonly TimeSpan ScriptConfirmationLife = TimeSpan.FromMinutes(2);
    public const int MaxScriptConfirmations = 64;
    readonly byte[] confirmationSalt = RandomNumberGenerator.GetBytes(32);
    readonly Dictionary<string, long> scriptGeneration = [];
    readonly Dictionary<string, (string Token, string Op, long Generation, IProtocolChannel Channel, long Issued)> confirmations = [];

    long GenerationOf(string name) => scriptGeneration.TryGetValue(name, out var g) ? g : 0;

    // Called with the gate held: the script's credentials are no longer what an earlier confirmation was asked for.
    void BumpGeneration(string name) => scriptGeneration[name] = GenerationOf(name) + 1;

    static string NameOf(string principal) => principal[(principal.LastIndexOf('/') + 1)..];

    internal string IssueScriptConfirmation(string op, string name, IProtocolChannel channel)
    {
        lock (gate)
        {
            foreach (var stale in confirmations.Where(c => time.GetElapsedTime(c.Value.Issued) >= ScriptConfirmationLife).Select(c => c.Key).ToList())
            { confirmations.Remove(stale); }
            while (!confirmations.ContainsKey(name) && confirmations.Count >= MaxScriptConfirmations)
            { confirmations.Remove(confirmations.MinBy(c => c.Value.Issued).Key); }
            var generation = GenerationOf(name);
            var seed = System.Text.Encoding.UTF8.GetBytes($"{machine}|{op}|{name}|{generation}|").Concat(RandomNumberGenerator.GetBytes(16)).ToArray();
            var token = BlobFormat.Base64Url(HMACSHA256.HashData(confirmationSalt, seed));
            confirmations[name] = (token, op, generation, channel, time.GetTimestamp());
            return token;
        }
    }

    internal bool ConsumeScriptConfirmation(string? token, string op, string name, IProtocolChannel channel)
    {
        lock (gate)
        {
            // Used up by any presentation, right or wrong; the generation then moves on.
            var found = confirmations.Remove(name, out var held);
            var ok = found && token is not null
                && CryptographicOperations.FixedTimeEquals(System.Text.Encoding.ASCII.GetBytes(held.Token), System.Text.Encoding.ASCII.GetBytes(token))
                && held.Op == op && ReferenceEquals(held.Channel, channel) && held.Generation == GenerationOf(name)
                && time.GetElapsedTime(held.Issued) < ScriptConfirmationLife;
            BumpGeneration(name);
            return ok;
        }
    }

    // The confirmation is consumed under the store's lock (ConsumeScriptConfirmation is the one atomic winner); the audit attempt and the
    // change then run with no store lock held. Holding it across the audit append would stall every other store call for as long as that
    // call waits on the audit log's own lock, up to two seconds (#3883 receipt 7101860025). The write itself takes the lock it needs.
    internal T RunScriptPress<T>(string? token, string op, string name, IProtocolChannel channel, Func<T> act)
    {
        if (!ConsumeScriptConfirmation(token, op, name, channel))
        { throw new InvalidOperationException("refused: this needs the person's press with a fresh confirmation for this action and script, used once within two minutes on the same connection; ask scripts.confirm again"); }
        return act();
    }

    internal void SetFleetLaunch(string name, bool enabled)
    {
        lock (gate)
        {
            if (problem is not null) { throw new InvalidOperationException("script credentials are unavailable"); }
            BumpGeneration(name);
            var matches = records.FindAll(r => r.Credential.Kind == "script"
                && r.Credential.Principal == $"script:{machine}/{name}" && r.Credential.ExpiresAt > time.GetUtcNow());
            if (matches.Count == 0) { throw new InvalidOperationException("no live script credential exists for that name"); }
            if (enabled && FleetGrant.CheckGrant(matches[0].Credential with { FleetLaunch = true }) is { } why)
            { throw new InvalidOperationException($"refused: {why}"); }
            foreach (var r in matches) { records[records.IndexOf(r)] = r with { Credential = r.Credential with { FleetLaunch = enabled } }; }
            try { Save(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Fault($"could not save the fleet grant: {e.Message}");
                throw new InvalidOperationException("could not save the fleet grant; the credential store is unavailable", e);
            }
            if (problem is not null) { throw new InvalidOperationException("could not save the fleet grant"); }
        }
    }

    // A session's process ended: whatever it held dies with it (§3.4 "Revocation").
    public int RevokeEnded(Func<int, DateTimeOffset, bool> sameProcessAlive)
    {
        lock (gate)
        {
            var before = records.Count;
            Remove(r => r.Credential.RootPid > 0 && !sameProcessAlive(r.Credential.RootPid, r.Credential.RootStartUtc) && Gone(r.Credential.RootPid, r.Credential.RootStartUtc), EndedCredentials.ProcessEnded);
            return before - records.Count;
        }
    }

    void Prune(DateTimeOffset now) => Remove(r => r.Credential.ExpiresAt <= now, EndedCredentials.Expired);

    bool Remove(Predicate<Record> which, string why)
    {
        var gone = records.Where(r => which(r)).ToList();
        if (why == EndedCredentials.Expired) { gone = gone.Except(BlockExpired(gone)).ToList(); }
        if (gone.Count == 0) { return false; }
        records.RemoveAll(gone.Contains);
        // Revoke, expiry and rotation all end here: a script whose credentials changed is not what an earlier confirmation was asked for.
        foreach (var r in gone.Where(r => r.Credential.Kind == "script" && r.Credential.Principal is not null)) { BumpGeneration(NameOf(r.Credential.Principal!)); }
        foreach (var r in gone) { log($"agent credentials: revoked {r.Credential.Id} for {PrincipalOf(r.Credential)}: {why}"); }
        try { Save(); }
        catch (IOException e) { Fault($"could not save: {e.Message}"); }
        catch (UnauthorizedAccessException e) { Fault($"could not save: {e.Message}"); }
        // After the record is gone from disk, and guarded: a job that will not let go can never keep a revoked credential alive.
        foreach (var r in gone) { LetGo(r.Hash); }
        Remember(gone, why);
        return true;
    }

    // Called with the gate held, once the records are gone.
    void Remember(IEnumerable<Record> gone, string why)
    {
        var now = time.GetUtcNow();
        ended.Add(gone.Select(r => new EndedCredentials.Entry(r.Hash, r.Credential.Id, PrincipalOf(r.Credential), why,
            why == EndedCredentials.Expired ? r.Credential.ExpiresAt : now)));
    }

    void LetGo(string key)
    {
        try { jobs?.Release(key); }
        catch (Exception e) { log($"agent credentials: a session job could not be let go ({e.GetType().Name})"); }
    }

    void Load()
    {
        if (!File.Exists(path)) { return; }
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length > 4 * 1024 * 1024) { throw new JsonException("store exceeds its byte bound"); }
            var saved = JsonSerializer.Deserialize<Saved>(file, Json) ?? throw new JsonException("empty store");
            if (saved.Version != 1 || saved.Records is null || saved.Records.Length > MaxCredentials) { throw new JsonException("unsupported store"); }
            foreach (var r in saved.Records)
            {
                if (r?.Credential is { Kind: "script", Principal: { } principal } c && r.Hash is { Length: 64 } && IsHex(r.Hash)
                    && principal.IndexOf('/') is var slash && slash > "script:".Length
                    && ValidScript(c, principal["script:".Length..slash]))
                { RememberScript(r); }
            }
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var r in saved.Records)
            {
                if (r?.Credential is not { } c || r.Hash is not { Length: 64 } || !IsHex(r.Hash) || c.Id is not { Length: > 0 } || !ids.Add(c.Id)
                    || !AgentProtocol.Scopes.Contains(c.Scope, StringComparer.Ordinal) || c.Chain is null
                    || !(c.Kind == "session" ? !c.FleetLaunch && ValidSession(c.Session) && c.Principal is null && c.ScheduledTask is null
                        : c.Kind == "script" && ValidScript(c, machine) && c.ScheduledTask?.Valid() != false))
                {
                    throw new JsonException("invalid credential record");
                }
                records.Add(r);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            records.Clear();
            Fault($"could not read {FileName}: {e.Message}");
        }
    }

    void Fault(string why)
    {
        problem = why;
        log($"agent credentials: {why}; no agent credential is accepted or issued until it is fixed");
    }

    void Save() => Save(records);

    void Save(IReadOnlyCollection<Record> which)
    {
        if (problem is not null) { throw new IOException("the credential store is faulted; no changes were saved"); }
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new Saved(1, [.. which]), Json));
        File.Move(temp, path, overwrite: true);
    }

    static string Hash(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(token)));

    static bool IsHex(string s) => s.All(Uri.IsHexDigit);

    internal static bool ValidScript(AgentCredential c, string machine)
    {
        return AgentPrincipal.ValidScriptIdentity(c.Principal, machine)
            && c.Session == "" && c.LaunchId == "" && c.RootPid == 0 && c.RootStartUtc == default
            && c.Scope == AgentProtocol.ScopeReadReply && c.Depth == 0 && c.Chain is { Length: 0 }
            && c.IssuedAt != default && c.ExpiresAt > c.IssuedAt
            && c.ExpiresAt - c.IssuedAt <= TimeSpan.FromDays(DefaultScriptDays);
    }

    internal static bool ValidScriptPart(string? value) => AgentPrincipal.ValidScriptPart(value);

    // A session id is at most 36 characters (a UUID).
    internal static bool ValidSession(string? s) => s is { Length: > 0 and <= 36 } && s.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}
