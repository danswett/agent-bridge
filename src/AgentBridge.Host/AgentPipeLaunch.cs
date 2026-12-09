using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed record AgentLaunchStatus(string Request, string State, string? Session, string? Code,
    DateTimeOffset QueuedAt, DateTimeOffset ChangedAt, DateTimeOffset? KeptUntil, string? Permissions = null);

// #3237 S3: session.launch on the pipe from a live read+reply+launch agent credential, with the
// caller's request id on the record HA's launch card uses (#2743), and launch.status to read it.
// The record keeps no principal, so an id is kept under a hash of the principal and the id:
// another caller's id never matches, and reading it finds nothing.
public sealed class AgentPipeLaunch(string folder, AgentCredentials credentials, SessionService sessions,
    AgentAuditLog audit, LaunchRequestStore? store, string? storeProblem, TimeProvider? time = null, FleetGrantLaunch? fleetGrants = null)
{
    readonly AgentLaunchCallerCheck callers = new(audit, time);
    readonly LocalApi.RefusalAudits refusals = new(time ?? TimeProvider.System);
    readonly TimeProvider clock = time ?? TimeProvider.System;
    readonly Dictionary<Guid, (string Principal, string Request, string Key, FleetLaunchContext? Fleet, bool Unmetered)> unconfirmed = [];

    public const string StatusOp = "launch.status";
    const string Prefix = "pipe-";
    internal LaunchRequestStore? Requests => store;

    internal static string Key(string principal, string request) =>
        Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(principal + "\n" + request)))[..59];

    internal static Guid LaunchId(string principal, string request) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes("launcher\n" + Key(principal, request))).AsSpan(0, 16));

    // At host start, before any pipe launch: the store's open already settles a launching record as
    // failed "restarted"; a pipe launch still queued is settled here as unconfirmed, never launched
    // later. Only this host's own "pipe-" records; HA's are left to HA's restore.
    public static void Restore(LaunchRequestStore? store)
    {
        foreach (var r in store?.All().Where(r => !r.Finished && r.Id.StartsWith(Prefix, StringComparison.Ordinal)).ToList() ?? [])
        { Save(() => store!.Fail(r.Id, "unconfirmed")); }
    }

    // Again at dispatch, after the launch service's own waits: the credential, grant and policy as they are now.
    string? Still(AgentCredential? caller, LaunchRequest r)
    {
        if (caller is not null && !credentials.IsLive(caller)) { return "the credential is no longer live"; }
        var (policy, problem) = HostSettings.CurrentAgents(folder);
        var grant = problem is null && policy.Enabled ? policy.InboundLocal.Launch : null;
        if (grant is null || !grant.Agents.Contains(r.Agent ?? "", StringComparer.Ordinal) || !grant.Workspaces.Contains("approved", StringComparer.Ordinal)
            && !grant.Workspaces.Contains(r.Workspace ?? "", StringComparer.Ordinal))
        { return "this machine no longer lets agents launch this agent in this workspace"; }
        return credentials.LaunchGate.CheckPolicy() is { Allowed: false } off ? off.Reason ?? "agent launch is off on this machine" : null;
    }

    // Who is launching: a local credential, or (G9) a remote subject its source host attested, with no local credential.
    internal readonly record struct LaunchCaller(string Principal, string[] Chain, AgentCredential? Credential);
    LaunchCaller Local(AgentCredential caller) => new(credentials.PrincipalOf(caller), caller.Chain, caller);

    public Task<LaunchResult> LaunchAsync(AgentCredential caller, JsonElement data) => LaunchAsync(Local(caller), data, null);
    public Task<FleetLaunchReceipt> LaunchGrantedAsync(AgentCredential caller, JsonElement data) =>
        GrantedAsync(Local(caller), caller.Session, data, (grants, input) => grants.PrepareAsync(caller, input));
    internal Task<FleetLaunchReceipt> LaunchGrantedRemoteAsync(GrantSubject subject, FleetLaunchInput input) =>
        GrantedAsync(new(AgentProtocol.Principal(subject.SourceHost, subject.Session), [], null), subject.Session,
            JsonSerializer.SerializeToElement(input, ProtocolJson.Options), (grants, parsed) => grants.PrepareRemoteAsync(subject, parsed),
            () => (fleetGrants ?? throw new FleetLaunchDenied("unavailable")).RemoteSubject(subject));
    // #4170: a refusal the receiver makes after the envelope verified. The caller is the authenticated peer device; its subject is not
    // known to be named by any grant, so the principal says only the device. Uses the same limiter as every other refused launch.
    internal string AuditRemoteRefusal(string device, FleetLaunchInput input, string reason)
    {
        try { LocalApi.AuditRefusal(AgentProtocol.Principal(device, "unmatched"), [], LaunchProtocol.Launch, JsonSerializer.SerializeToElement(input, ProtocolJson.Options), audit, reason, refusals); }
        catch (InvalidOperationException) { return "audit-unavailable"; }
        return reason;
    }
    async Task<FleetLaunchReceipt> GrantedAsync(LaunchCaller caller, string session, JsonElement data,
        Func<FleetGrantLaunch, FleetLaunchInput, Task<FleetLaunchContext>> prepare, Action? remote = null)
    {
        FleetLaunchInput? input = null;
        FleetLaunchContext? context = null;
        try
        {
            input = FleetGrantLaunch.Parse(data);
            if (FleetGrantLaunch.Ungranted(input)) { return await UngrantedAsync(caller, session, input, remote); }
            if (fleetGrants is null) { throw new FleetLaunchDenied("unavailable"); }
            context = await prepare(fleetGrants, input);
            if (context.Replay is { } replay) { return replay; }
            var result = await LaunchAsync(caller, JsonSerializer.SerializeToElement(context.Request, ProtocolJson.Options), context);
            return fleetGrants.Finish(context, result);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            if (context?.Starting == true) { return fleetGrants!.Finish(context, new(LaunchOutcome.Unconfirmed)); }
            var reason = e is FleetLaunchDenied ? e.Message : e is JsonException ? "bad-argument" : "policy";
            try { LocalApi.AuditRefusal(caller.Principal, caller.Chain, LaunchProtocol.Launch, data, audit, reason, refusals); }
            catch (InvalidOperationException) { reason = "audit-unavailable"; }
            return context?.Admitted == true ? fleetGrants!.Finish(context, new(LaunchOutcome.Refused, reason))
                : FleetGrantLaunch.Receipt(context, new(LaunchOutcome.Refused), input, reason);
        }
    }
    // Phase 1 (owner Dec 8, #6381; #6384): a fleet launch whose grant is the all-zero id runs the ordinary agent launch pipeline
    // under the launching agent's own principal, local or remote. The own-account boundary (the local credential, or the signed
    // own-account envelope a remote one arrived in), the kill switch and the launch gate stay; no grant store, counters or caps.
    async Task<FleetLaunchReceipt> UngrantedAsync(LaunchCaller caller, string session, FleetLaunchInput input, Action? remote)
    {
        string? Check()
        {
            try { remote?.Invoke(); }
            catch (FleetLaunchDenied e) { return e.Message; }
            if (input.WatchUntil is not null && caller.Credential is { } local
                && (!credentials.IsLive(local) || local.Scope != AgentProtocol.ScopeReadReplyLaunch)) { return "policy"; }
            return UngrantedGate(session, input);
        }
        if (Check() is { } why) { throw new FleetLaunchDenied(why); }
        if (input.Target is { } target && (fleetGrants?.Device is not { Length: 32 } device
            || target != device && target != "agent_bridge_" + device[..16])) { throw new FleetLaunchDenied("target-offline"); }
        if (input.WatchUntil is { } deadline)
        {
            var sourceRequest = input.Request.ToString("D");
            var key = Key(caller.Principal, sourceRequest);
            if (store is null) { throw new FleetLaunchDenied("unavailable"); }
            if (store.Get(key) is null) { throw new FleetLaunchDenied("scope"); }
            // A peer names its own deadline: hold the watch at most 15 minutes (past the CLI's 600 s default), then answer what is recorded.
            await store.WatchAsync(key, new[] { deadline, clock.GetUtcNow().AddMinutes(15) }.Min());
            if (Check() is { } stopped) { throw new FleetLaunchDenied(stopped); }
            var watched = Told(store.Get(key) ?? throw new FleetLaunchDenied("scope"));
            var permissions = watched.Session is { } sessionId
                ? sessions.AgentLaunchPermissions(LaunchId(caller.Principal, sourceRequest).ToString("D"), caller.Principal, sessionId) : null;
            var confirmed = watched.Outcome == LaunchOutcome.Started && permissions is not null;
            return new(input.Request, Guid.Empty, 0, watched.Outcome == LaunchOutcome.Started && !confirmed
                ? watched with { Outcome = LaunchOutcome.Unconfirmed } : watched, permissions, confirmed, null, null);
        }
        var request = new LaunchRequest { Request = input.Request.ToString("D"), Agent = input.Agent, Workspace = input.Workspace,
            FleetName = input.Name, Model = input.Model, Effort = input.Effort, Context = input.Context,
            Profile = input.Agent == "agency" ? input.LaunchProfile : null, Permissions = input.Permissions ?? "ask", Prompt = input.Prompt,
            DisplayRole = input.DisplayRole, Claim = input.Claim, EndWhenIdle = input.EndWhenIdle,
            QueueDeadline = input.QueueDeadline, FollowingDeadline = input.FollowingDeadline };
        LaunchResult result;
        // Every refusal before dispatch says "refused:"; anything else may come after a process started, so it is unconfirmed.
        try { result = await LaunchAsync(caller, JsonSerializer.SerializeToElement(request, ProtocolJson.Options), null, fleetPath: true, Check); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or TimeoutException
            || e is InvalidOperationException && e is not FleetLaunchDenied && !e.Message.StartsWith("refused:", StringComparison.Ordinal))
        { result = new(LaunchOutcome.Unconfirmed); }
        var used = result.Launched?.Permissions ?? request.Permissions;
        var registered = result is { Outcome: LaunchOutcome.Started, Session: not null } && used is "ask" or "allowAll";
        return new(input.Request, Guid.Empty, 0, new(result.Outcome) { Session = result.Session }, registered ? used : null, registered,
            null, null, result.Outcome is LaunchOutcome.Started or LaunchOutcome.Unconfirmed ? null : FleetGrantLaunch.Reason(result));
    }

    // The Phase 1 gate, checked before the launch pipeline and again at dispatch after its waits.
    string? UngrantedGate(string session, FleetLaunchInput input)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null || settings.SectionProblems.Any()) { return "policy"; }
        if (settings.ReadOnly || !settings.Launch.Enabled || !settings.Agents.Enabled || !settings.Agents.LaunchEnabled) { return "kill-switch"; }
        if (credentials.FleetGrant.Disk.Refusal() is not null) { return "diskLow"; }
        return settings.Agents.Excludes(session) || settings.Agents.ExcludedWorkspaces.Contains(input.Workspace)
            || input.Agent == "agency" && input.LaunchProfile is { } profile
                && settings.Agents.InboundLocal.Launch?.Profiles.Contains(profile, StringComparer.Ordinal) != true
            || input.Permissions == LaunchProtocol.AllowAll && settings.Agents.InboundLocal.Launch?.AllowAllLaunch != true ? "scope" : null;
    }

    async Task<LaunchResult> LaunchAsync(LaunchCaller caller, JsonElement data, FleetLaunchContext? fleet, bool fleetPath = false, Func<string?>? recheck = null)
    {
        // Fleet refusals (granted or Phase 1 ungranted) are audited once by the outer catch, using the same limiter as legacy launches.
        fleetPath |= fleet is not null;
        InvalidOperationException Refusal(string why) =>
            fleetPath ? new($"refused: {why}") : Refused(caller.Credential!, data, why);
        var principal = caller.Principal;
        if (store is null) { throw Refusal($"the launch request record can't be used ({storeProblem ?? "not open"}); no request with an id is launched"); }
        LaunchRequest? request = null;
        try { request = data.ValueKind == JsonValueKind.Object ? data.Deserialize<LaunchRequest>(ProtocolJson.Options) : null; }
        catch (JsonException) { }
        if (request is null || !Guid.TryParseExact(request.Request, "D", out var asked))
        { throw Refusal("a launch needs its own request id, a UUID"); }
        request = request with { Request = asked.ToString("D") };
        var (settings, settingsProblem) = HostSettings.Load(folder);
        var (policy, policyProblem) = HostSettings.CurrentAgents(folder);
        if (settingsProblem is not null || policyProblem is not null) { throw Refusal("the launch settings cannot be read safely"); }
        if (AgentLaunchRequestCheck.Check(data, request.Agent is { } named ? settings.Launch.Agent(named).ExtraArgs : [], fleetPath) is { } invalid)
        { throw Refusal(invalid); }
        var grant = policy.Enabled ? policy.InboundLocal.Launch : null;
        var approved = settings.Launch.Workspaces.Where(w => w.Isolate && grant is not null
            && (grant.Workspaces.Contains("approved", StringComparer.Ordinal) || grant.Workspaces.Contains(w.Label, StringComparer.Ordinal)))
            .Select(w => w.Label).ToArray();
        // A remote subject has no local credential: its source host attested scope/depth, and the grant gate checks the workspace.
        if (caller.Credential is { } local && callers.Check(local, principal, request.Request, request.Workspace, approved) is { Allowed: false } denied)
        { throw new InvalidOperationException($"refused: {denied.Reason}"); }
        if (caller.Credential is null && fleet is null && !approved.Contains(request.Workspace ?? "", StringComparer.Ordinal))
        { throw Refusal("the launch must name a workspace this machine lets agents launch in"); }
        if (grant is null || request.Agent is null || !grant.Agents.Contains(request.Agent, StringComparer.Ordinal))
        { throw Refusal("the launch must name an agent this machine lets agents start (agents.inbound.local.launch.agents)"); }

        var key = Key(principal, request.Request);
        var gate = credentials.LaunchGate;
        if (gate.CheckPolicy() is { Allowed: false } off) { throw Refusal(off.Reason ?? "agent launch is off on this machine"); }
        var binding = fleet?.Binding ?? LaunchService.RequestBinding(request);
        EnqueueResult held;
        try { held = store.Enqueue(key, binding, request); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw Refusal("the launch request record could not be written; nothing was launched"); }
        if (held.Status == EnqueueStatus.Existing) { return Told(held.Record!); }
        if (held.Status != EnqueueStatus.Added)
        {
            throw Refusal(held.Status switch
            {
                EnqueueStatus.Conflict => "requestReused: this request id was used already for a different launch; nothing was launched",
                EnqueueStatus.Used => "requestUsed: this request id was used already and its outcome is no longer kept; it is not launched again",
                _ => "busy: too many launch requests are kept on this machine; try again in a moment",
            });
        }
        var unmetered = fleetPath && fleet is null;
        var verdict = unmetered ? gate.CheckPolicy() : gate.CheckLaunch(principal, request.Request, binding);
        if (!verdict.Allowed)
        {
            Save(() => store.Refuse(key, "refused"));
            var why = verdict.Reason + (verdict.RetryAfterSeconds > 0 ? $"; retry after {verdict.RetryAfterSeconds}s" : "");
            // The gate audits its own rate and live-limit refusals.
            if (verdict.Reason is AgentLimitVerdict.RateLimited || verdict.Reason?.StartsWith(AgentLimitVerdict.LiveLimited, StringComparison.Ordinal) == true)
            { throw new InvalidOperationException($"refused: {why}"); }
            throw Refusal(why ?? "agent launch is refused");
        }
        // The launcher hears an id of this caller's own, so no other launch (HA's or another caller's)
        // shares its events or audit rows. Pending first: a registration may come before the launch returns.
        var id = LaunchId(principal, request.Request);
        if (fleet is not null)
        {
            try { fleetGrants!.Admit(fleet); }
            catch (FleetLaunchDenied) { gate.LaunchFinished(principal, request.Request); Save(() => store.Refuse(key, "refused")); throw; }
        }
        sessions.PublishLaunchAlias(principal, request.Request, request with { Request = id.ToString("D") }, new(LaunchOutcome.Unconfirmed));
        Pending(id, principal, request.Request, key, fleet, unmetered);
        // Launching on the record first: a restart from here reads it as unconfirmed, never as one to start.
        try { store.Begin(key); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (Take(id) is not null) { gate.LaunchFinished(principal, request.Request); }
            throw Refusal("the launch request record could not be written; nothing was launched");
        }
        // An exception from here leaves the record launching and the slot held: something may have started.
        if (fleet is not null) { fleet.Starting = true; }
        var result = await sessions.LaunchAgentAsync(request with { Request = id.ToString("D") }, principal, audit,
            () => fleet is null ? recheck?.Invoke() ?? Still(caller.Credential, request)
                : caller.Credential is { } local ? fleetGrants!.Check(fleet, local) : fleetGrants!.CheckRemote(fleet), fleet?.Input.Grant.ToString(),
            confirmed: fleet is null ? null : session => Registered(id, session, confirmed: true));
        sessions.PublishLaunchAlias(principal, request.Request, request with { Request = id.ToString("D") }, result);
        if (result is { Outcome: LaunchOutcome.Started, Session: { } session })
        {
            // A registration is told before its outcome, so one still pending here is the audit's replay of
            // an earlier start (perhaps long ended): nothing new is live, and its slot is let go.
            if (Take(id) is not null) { gate.LaunchFinished(principal, request.Request); }
            Save(() => store.Launched(key, session));
        }
        else if (result.Outcome is LaunchOutcome.Busy or LaunchOutcome.Refused)
        {
            if (Take(id) is not null) { gate.LaunchFinished(principal, request.Request); }
            Save(() => store.Refuse(key, result.Outcome == LaunchOutcome.Busy ? "busy" : "refused"));
            try { LocalApi.AuditRefusal(principal, caller.Chain, LaunchProtocol.Launch, data, audit, result.Reason ?? "the launch service refused", refusals); }
            catch (InvalidOperationException) { }
        }
        else if (result.Outcome == LaunchOutcome.Failed) { Failed(id); }
        // Unconfirmed stays launching and holds its live slot: the launcher's registration or failure settles
        // both, and one it stops following without either keeps them until the host restarts (closed, not open).
        return result;
    }

    // Reads only the caller's own record: the key hashes the principal, so another caller's id finds nothing.
    public AgentLaunchStatus Status(AgentCredential caller, JsonElement data)
    {
        if (caller.Scope != AgentProtocol.ScopeReadReplyLaunch) { throw new InvalidOperationException("refused: reading a launch's outcome needs read+reply+launch scope"); }
        if (store is null) { throw new InvalidOperationException($"refused: the launch request record can't be used ({storeProblem ?? "not open"})"); }
        var asked = data.ValueKind == JsonValueKind.Object && data.TryGetProperty("request", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
        if (!Guid.TryParseExact(asked, "D", out var id)) { throw new ArgumentException($"{StatusOp} needs the launch's request id, a UUID"); }
        var request = id.ToString("D");
        var key = Key(credentials.PrincipalOf(caller), request);
        var record = store.Get(key) ?? throw new InvalidOperationException(store.Expired(key)
            ? $"refused: requestUsed: launch request {request} of this caller has expired; its outcome is no longer kept and it is not launched again"
            : $"refused: no launch request {request} of this caller is kept; outcomes are kept {LaunchRequestStore.Retention.TotalMinutes:0} minutes");
        return new(request, record.State.ToString().ToLowerInvariant(), record.Session, record.Code, record.QueuedAt, record.ChangedAt,
            record.Finished ? record.ChangedAt + LaunchRequestStore.Retention : null,
            record.State == LaunchRequestState.Launched && record.Session is { } session
                ? sessions.AgentLaunchPermissions(LaunchId(credentials.PrincipalOf(caller), request).ToString("D"), credentials.PrincipalOf(caller), session) : null);
    }

    public async Task<AgentLaunchStatus> WatchAsync(AgentCredential caller, JsonElement data, Task closed)
    {
        var (request, deadline) = LaunchWatch.Read(data);
        Status(caller, data);
        using var stop = new CancellationTokenSource();
        var watching = store!.WatchAsync(Key(credentials.PrincipalOf(caller), request), deadline, stop.Token);
        await Task.WhenAny(watching, closed);
        if (closed.IsCompleted) { stop.Cancel(); }
        await watching;
        if (!credentials.IsLive(caller)) { throw new InvalidOperationException("refused: the credential is no longer live"); }
        return Status(caller, data);
    }

    // The launcher's word on a launch (ISessionLauncher's events), also after it answered unconfirmed.
    public void Registered(Guid id, string session) => Registered(id, session, confirmed: false);

    void Registered(Guid id, string session, bool confirmed)
    {
        if (Take(id, unverifiedRegistration: !confirmed) is not { } p) { return; }
        if (!p.Unmetered)
        { try { credentials.LaunchGate.LaunchStarted(p.Principal, p.Request, session, fleet: p.Fleet is not null); } catch (InvalidOperationException) { } }
        Save(() => store!.Launched(p.Key, session));
        if (p.Fleet is { } fleet) { fleetGrants!.Finish(fleet, new(LaunchOutcome.Started) { Session = session }); }
    }

    public void Failed(Guid id)
    {
        if (Take(id) is not { } p) { return; }
        credentials.LaunchGate.LaunchFinished(p.Principal, p.Request);
        Save(() => store!.Fail(p.Key, "failed"));
        if (p.Fleet is { } fleet) { fleetGrants!.Finish(fleet, new(LaunchOutcome.Failed, "policy")); }
    }

    // A record write that fails after the launch decided keeps the record as it was; the gate is settled regardless.
    static void Save(Func<bool> move)
    {
        try { move(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Pending(Guid id, string principal, string request, string key, FleetLaunchContext? fleet, bool unmetered) { lock (unconfirmed) { unconfirmed[id] = (principal, request, key, fleet, unmetered); } }

    (string Principal, string Request, string Key, FleetLaunchContext? Fleet, bool Unmetered)? Take(Guid id, bool unverifiedRegistration = false)
    {
        lock (unconfirmed)
        {
            if (!unconfirmed.TryGetValue(id, out var p) || unverifiedRegistration && p.Fleet is not null) { return null; }
            unconfirmed.Remove(id);
            return p;
        }
    }

    static LaunchResult Told(LaunchRequestRecord r) => r.State switch
    {
        LaunchRequestState.Launched => new(LaunchOutcome.Started) { Session = r.Session },
        LaunchRequestState.Refused => new(r.Code == "busy" ? LaunchOutcome.Busy : LaunchOutcome.Refused, "this request was refused already; it is not launched again"),
        LaunchRequestState.Failed when r.Code == "failed" => new(LaunchOutcome.Failed, "this request failed already; it is not launched again"),
        _ => new(LaunchOutcome.Unconfirmed, "whether this request started is not known; it is not launched again, so check the machine"),
    };

    InvalidOperationException Refused(AgentCredential caller, JsonElement data, string why)
    {
        LocalApi.AuditRefusal(credentials.PrincipalOf(caller), caller.Chain, LaunchProtocol.Launch, data, audit, why, refusals);
        return new InvalidOperationException($"refused: {why}");
    }
}
