using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

public sealed record AgentLaunchStatus(string Request, string State, string? Session, string? Code,
    DateTimeOffset QueuedAt, DateTimeOffset ChangedAt, DateTimeOffset? KeptUntil);

// #3237 S3: session.launch on the pipe from a live read+reply+launch agent credential, with the
// caller's request id on the record HA's launch card uses (#2743), and launch.status to read it.
// The record keeps no principal, so an id is kept under a hash of the principal and the id:
// another caller's id never matches, and reading it finds nothing.
public sealed class AgentPipeLaunch
{
    readonly string folder;
    readonly AgentCredentials credentials;
    readonly SessionService sessions;
    readonly AgentAuditLog audit;
    readonly LaunchRequestStore? store;
    readonly string? storeProblem;
    readonly FleetGrantLaunch? fleetGrants;
    readonly AgentLaunchCallerCheck callers;
    readonly LocalApi.RefusalAudits refusals;
    readonly TimeProvider clock;
    readonly Dictionary<Guid, (string Principal, string Request, string Key, FleetLaunchContext? Fleet)> unconfirmed = [];
    // #10503 S2: the Chief's launches into agents.chiefRole, each handing the seat to its session at bind (HandOff).
    readonly Dictionary<Guid, (AgentCredential From, string Principal, string Role)> handoffs = [];
    // The host log: a refused fleet launch names its request and its cause here, and a 'policy' refusal says which check it was,
    // since the receipt and audit carry only the fixed code.
    public Action<string>? Log { get; set; }

    public AgentPipeLaunch(string folder, AgentCredentials credentials, SessionService sessions,
        AgentAuditLog audit, LaunchRequestStore? store, string? storeProblem, TimeProvider? time = null, FleetGrantLaunch? fleetGrants = null)
    {
        this.folder = folder;
        this.credentials = credentials;
        this.sessions = sessions;
        this.audit = audit;
        this.store = store;
        this.storeProblem = storeProblem;
        this.fleetGrants = fleetGrants;
        callers = new(audit, time);
        clock = time ?? TimeProvider.System;
        refusals = new(clock);
        sessions.ObserveAgentLaunches(this, credentials.LaunchGate);
    }

    public const string StatusOp = "launch.status";
    const string Prefix = "pipe-";
    internal LaunchRequestStore? Requests => store;

    internal static string Key(string principal, string request) =>
        Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(principal + "\n" + request)))[..59];

    internal static Guid LaunchId(string principal, string request) => LaunchIdOf(Key(principal, request));

    static Guid LaunchIdOf(string key) => new(SHA256.HashData(Encoding.UTF8.GetBytes("launcher\n" + key)).AsSpan(0, 16));

    // The launcher's (and so the provenance's) id for a stored pipe request record's id; null for any other record (#5650).
    internal static Guid? LaunchIdOfRecord(string recordId) => recordId.StartsWith(Prefix, StringComparison.Ordinal) ? LaunchIdOf(recordId) : null;

    // At host start, before any pipe launch: the store's open already settles a launching record as
    // failed "restarted"; a pipe launch still queued is settled here as unconfirmed, never launched
    // later. Only this host's own "pipe-" records; HA's are left to HA's restore.
    public static void Restore(LaunchRequestStore? store)
    {
        foreach (var r in store?.All().Where(r => !r.Finished && r.Id.StartsWith(Prefix, StringComparison.Ordinal)).ToList() ?? [])
        { Save(() => store!.Fail(r.Id, "unconfirmed")); }
    }

    // Again at dispatch, after the launch service's own waits: the credential, grant and policy as they are now.
    string? Still(AgentCredential caller, LaunchRequest r)
    {
        if (!credentials.IsLive(caller)) { return "the credential is no longer live"; }
        var (policy, problem) = HostSettings.CurrentLaunchAgents(folder);
        var grant = problem is null && policy.Enabled ? policy.InboundLocal.Launch : null;
        if (grant is null || !grant.Agents.Contains(r.Agent ?? "", StringComparer.Ordinal) || !grant.Workspaces.Contains("approved", StringComparer.Ordinal)
            && !grant.Workspaces.Contains(r.Workspace ?? "", StringComparer.Ordinal))
        { return "this machine no longer lets agents launch this agent in this workspace"; }
        return credentials.LaunchGate.CheckPolicy() is { Allowed: false } off ? off.Reason ?? "agent launch is off on this machine" : null;
    }

    // Who is launching: a local credential, or (G9) a remote subject its source host attested, with no local credential.
    internal readonly record struct LaunchCaller(string Principal, string[] Chain, AgentCredential? Credential);
    // S3 row 3b: the remote route's start-slot revalidation of its source (LaunchSlotChallenger.ProveAsync). Unset, a remote launch
    // starts on the admission attestation as before; rollout across a fleet of mixed versions is its own decision.
    internal Func<FleetLaunchContext, Func<string?>, CancellationToken, Task<SlotProof>>? RemoteSlotProof { get; set; }
    // #10503 S2: FleetStopCommands.Chief; unset, no launch hands the Chief seat on.
    internal Func<AgentCredential, bool>? IsChief { get; set; }
    // The successor's launch-recorded incarnation, which the seat it is handed binds (SessionService.SeatableProcess).
    internal Func<string, AgentBridge.Host.Core.SessionProcess?>? SeatProcess { get; set; }
    LaunchCaller Local(AgentCredential caller) => new(credentials.PrincipalOf(caller), caller.Chain, caller);

    public Task<LaunchResult> LaunchAsync(AgentCredential caller, JsonElement data) => LaunchAsync(Local(caller), data, null);
    public Task<FleetLaunchReceipt> LaunchGrantedAsync(AgentCredential caller, JsonElement data, Task? closed = null) =>
        GrantedAsync(Local(caller), data, (grants, input) => grants.PrepareAsync(caller, input), closed);
    internal Task<FleetLaunchReceipt> LaunchGrantedRemoteAsync(GrantSubject subject, FleetLaunchInput input, Task? closed = null) =>
        GrantedAsync(new(AgentProtocol.Principal(subject.SourceHost, subject.Session), [], null),
            JsonSerializer.SerializeToElement(input, ProtocolJson.Options), (grants, parsed) => grants.PrepareRemoteAsync(subject, parsed),
            closed);
    // #4170: a refusal the receiver makes after the envelope verified. The caller is the authenticated peer device; its subject is not
    // known to be named by any grant, so the principal says only the device. Uses the same limiter as every other refused launch.
    internal string AuditRemoteRefusal(string device, FleetLaunchInput input, string reason)
    {
        try { LocalApi.AuditRefusal(AgentProtocol.Principal(device, "unmatched"), [], LaunchProtocol.Launch, JsonSerializer.SerializeToElement(input, ProtocolJson.Options), audit, reason, refusals); }
        catch (InvalidOperationException) { Write(Log, $"fleet launch {input.Request.ToString("N")[..8]}: refused {reason}; its refusal audit row was not written"); }
        return reason;
    }
    async Task<FleetLaunchReceipt> GrantedAsync(LaunchCaller caller, JsonElement data,
        Func<FleetGrantLaunch, FleetLaunchInput, Task<FleetLaunchContext>> prepare, Task? closed = null)
    {
        FleetLaunchInput? input = null;
        FleetLaunchContext? context = null;
        try
        {
            input = FleetGrantLaunch.Parse(data);
            if (fleetGrants is null) { throw new FleetLaunchDenied("unavailable"); }
            context = await prepare(fleetGrants, input);
            if (input.WatchUntil is not null) { return await WatchUngrantedAsync(caller, context, closed); }
            if (context.Replay is { } replay) { return replay; }
            var result = await LaunchAsync(caller, JsonSerializer.SerializeToElement(context.Request, ProtocolJson.Options), context);
            return fleetGrants.Finish(context, result);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException or TimeoutException)
        {
            if (context?.Starting == true) { return fleetGrants!.Finish(context, new(LaunchOutcome.Unconfirmed)); }
            var reason = e is FleetLaunchDenied ? e.Message : e is JsonException ? "bad-argument" : "policy";
            if (reason is "policy" or "account" or "settings") { Write(Log, $"fleet launch refused: request={input?.Request.ToString("D") ?? "none"} principal={Clean(caller.Principal)} reason={reason} cause={Cause(e)}"); }
            if (e is not FleetLaunchDenied && reason == "policy") { Write(Log, $"fleet launch {input?.Request.ToString("N")[..8] ?? "(unread)"}: refused policy ({e.Message})"); }
            try { LocalApi.AuditRefusal(caller.Principal, caller.Chain, LaunchProtocol.Launch, data, audit, reason, refusals); }
            // Owner (Dec 14): nothing launches either way, so an unwritten refusal row is logged and the refusal keeps its own reason.
            catch (InvalidOperationException) { Write(Log, $"fleet launch {input?.Request.ToString("N")[..8] ?? "(unread)"}: refused {reason}; its refusal audit row was not written"); }
            return context?.Admitted == true ? fleetGrants!.Finish(context, new(LaunchOutcome.Refused, reason))
                : FleetGrantLaunch.Receipt(context, new(LaunchOutcome.Refused), input, reason);
        }
    }
    // Only fixed host-side text: a denial's own detail, or a refusal's message. A JSON error may quote the request, so only its type is named.
    static string Cause(Exception e)
    {
        var text = e is FleetLaunchDenied denied ? denied.Detail ?? e.Message : e is InvalidOperationException ? e.Message : e.GetType().Name;
        return Clean(text.StartsWith("refused: ", StringComparison.Ordinal) ? text[9..] : text);
    }
    // A diagnostic line is best-effort: a failed log write never changes the audit, the receipt or the launch.
    internal static void Write(Action<string>? log, string line)
    {
        try { log?.Invoke(line); }
        catch (Exception e) when (e is IOException or ObjectDisposedException or UnauthorizedAccessException or System.Text.EncoderFallbackException) { }
    }
    // A remote principal carries the sender's stated session text: one line, at most 200 characters, no surrogates (a lone one fails UTF-8).
    internal static string Clean(string text)
    {
        text = new string([.. text.Select(c => char.IsControl(c) || char.IsSurrogate(c) || c is '\u2028' or '\u2029' ? ' ' : c)]);
        return text.Length > 200 ? text[..200] : text;
    }
    async Task<FleetLaunchReceipt> WatchUngrantedAsync(LaunchCaller caller, FleetLaunchContext context, Task? closed)
    {
        var input = context.Input;
        var key = Key(caller.Principal, input.Request.ToString("D"));
        if (store is null) { throw new FleetLaunchDenied("unavailable"); }
        if (store.Get(key) is not { } kept) { throw new FleetLaunchDenied("scope"); }
        // A watch confirms only the launch it names: a changed payload (permissions, prompt, workspace...) is not that request.
        if (kept.TextHash != LaunchRequestStore.Hash(context.Binding)) { throw new FleetLaunchDenied("duplicate-id"); }
        // A peer-supplied deadline can hold the watch for at most 15 minutes.
        using var stop = new CancellationTokenSource();
        var watching = store.WatchAsync(key, new[] { input.WatchUntil!.Value, clock.GetUtcNow().AddMinutes(15) }.Min(), stop.Token);
        await Task.WhenAny(watching, closed ?? watching);
        if (closed?.IsCompleted == true) { stop.Cancel(); }
        await watching;
        fleetGrants!.CheckWatch(context, caller.Credential);
        var record = store.Get(key) ?? throw new FleetLaunchDenied("scope");
        var receipt = fleetGrants!.Finish(context, Told(record, LaunchId(caller.Principal, input.Request.ToString("D"))));
        // The launch's own recorded refusal is terminal: no reason code, so the CLI reports it refused instead of pending.
        return record.State == LaunchRequestState.Refused ? receipt with { Reason = null } : receipt;
    }

    async Task<LaunchResult> LaunchAsync(LaunchCaller caller, JsonElement data, FleetLaunchContext? fleet)
    {
        // Fleet refusals (granted or Phase 1 ungranted) are audited once by the outer catch, using the same limiter as legacy launches.
        InvalidOperationException Refusal(string why) =>
            fleet is null ? Refused(caller.Credential!, data, why) : new($"refused: {why}");
        var principal = caller.Principal;
        if (store is null) { throw Refusal($"the launch request record can't be used ({storeProblem ?? "not open"}); no request with an id is launched"); }
        LaunchRequest? request = null;
        try { request = data.ValueKind == JsonValueKind.Object ? data.Deserialize<LaunchRequest>(ProtocolJson.Options) : null; }
        catch (JsonException) { }
        if (request is null || !Guid.TryParseExact(request.Request, "D", out var asked))
        { throw Refusal("a launch needs its own request id, a UUID"); }
        // The seat role never travels in this request's JSON; a fleet launch restores it from its own trusted, parsed input.
        request = request with { Request = asked.ToString("D"), SeatRole = fleet?.Request?.SeatRole, SeatClass = fleet?.Request?.SeatClass, Replaces = fleet?.Request?.Replaces };
        var (settings, settingsProblem) = HostSettings.Load(folder);
        var (policy, policyProblem) = HostSettings.CurrentLaunchAgents(folder);
        if (settingsProblem is not null || policyProblem is not null)
        { throw fleet is null ? Refusal("the launch settings cannot be read safely") : new FleetLaunchDenied("settings", "the launch settings cannot be read safely"); }
        if (AgentLaunchRequestCheck.Check(data, request.Agent is { } named ? settings.Launch.Agent(named).ExtraArgs : [], fleet is not null) is { } invalid)
        { throw Refusal(invalid); }
        var ungranted = fleet?.Ungranted == true;
        var grant = policy.Enabled ? policy.InboundLocal.Launch : null;
        // Ungranted (Phase 1, owner Dec 13 16:24): any approved workspace, plain or isolated; a grant: its isolated ones.
        var approved = settings.Launch.Workspaces.Where(w => ungranted || w.Isolate && grant is not null
            && (grant.Workspaces.Contains("approved", StringComparer.Ordinal) || grant.Workspaces.Contains(w.Label, StringComparer.Ordinal)))
            .Select(w => w.Label).ToArray();
        // A remote subject has no local credential: its source host attested scope/depth, and the grant gate checks the workspace.
        // Ungranted (restrictions off): FleetGrantLaunch.Subject already checked the credential and dispatch checks the workspace.
        if (!ungranted && caller.Credential is { } local && callers.Check(local, principal, request.Request, request.Workspace, approved) is { Allowed: false } denied)
        { throw new InvalidOperationException($"refused: {denied.Reason}"); }
        // A resume reopens in the session's own folder, which the launch service holds to an approved workspace.
        // Workspace approval is Phase 2 (#9067, owner u74 C1): a listed label or an existing folder by full path launches; only an unknown name refuses.
        if (ungranted && request.Agent is not null && request.Resume is null && !approved.Contains(request.Workspace, StringComparer.Ordinal)
            && !Folders.IsExistingPath(request.Workspace))
        { throw new FleetLaunchDenied(LaunchService.WorkspaceUnknownCode); }
        if (ungranted ? request.Agent is null
            : grant is null || request.Agent is null || !grant.Agents.Contains(request.Agent, StringComparer.Ordinal))
        {
            throw Refusal(ungranted ? "the launch must name an agent"
                : "the launch must name an agent this machine lets agents start (agents.inbound.local.launch.agents)");
        }

        var key = Key(principal, request.Request);
        var gate = credentials.LaunchGate;
        if (gate.CheckPolicy() is { Allowed: false } off) { throw Refusal(off.Reason ?? "agent launch is off on this machine"); }
        var binding = fleet?.Binding ?? LaunchService.RequestBinding(request);
        EnqueueResult held;
        try { held = store.Enqueue(key, binding, request); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw Refusal("the launch request record could not be written; nothing was launched"); }
        if (held.Status == EnqueueStatus.Existing)
        {
            // #9431: one a restart left failed "restarted" is matched to its audited start (same launcher id and binding) and settled.
            // #9821: the start it proved is told even when settling its record cannot be written.
            if (held.Record is { State: LaunchRequestState.Failed, Code: "restarted" }
                && await sessions.RecoverAgentLaunchAsync(request with { Request = LaunchId(principal, request.Request).ToString("D") },
                    principal, audit, fleet?.Input.Grant.ToString()) is { Outcome: LaunchOutcome.Started, Session: { } recovered })
            {
                Save(() => store.Recovered(key, recovered));
                return new(LaunchOutcome.Started) { Session = recovered };
            }
            return Told(store.Get(key) ?? held.Record!, LaunchId(principal, request.Request));
        }
        if (held.Status != EnqueueStatus.Added)
        {
            throw Refusal(held.Status switch
            {
                EnqueueStatus.Conflict => "requestReused: this request id was used already for a different launch; nothing was launched",
                EnqueueStatus.Used => "requestUsed: this request id was used already and its outcome is no longer kept; it is not launched again",
                _ => "the launch request id is not valid; nothing was launched",
            });
        }
        var verdict = ungranted ? gate.CheckPolicy() : gate.CheckLaunch(principal, request.Request, binding);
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
        if (fleet is not null && caller.Credential is { } chief && request.SeatRole is { } seatRole && seatRole == settings.Agents.ChiefRole
            && IsChief?.Invoke(chief) == true) { lock (unconfirmed) { handoffs[id] = (chief, principal, seatRole); } }
        Pending(id, principal, request.Request, key, fleet);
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
            () => fleet is null ? Still(caller.Credential!, request)
                : caller.Credential is { } local ? fleetGrants!.Check(fleet, local) : fleetGrants!.CheckRemote(fleet), fleet?.Input.Grant.ToString(),
            confirmed: fleet is null ? null : session => Registered(id, session, confirmed: true),
            slotProof: fleet is not null && caller.Credential is null && RemoteSlotProof is { } prove ? (final, ct) => prove(fleet, final, ct) : null);
        sessions.PublishLaunchAlias(principal, request.Request, request with { Request = id.ToString("D") }, result);
        if (result is { Outcome: LaunchOutcome.Started, Session: { } session })
        {
            // A registration is told before its outcome, so one still pending here is the audit's replay of
            // an earlier start (perhaps long ended): nothing new is live, and its slot is let go.
            // Nor does it hand the Chief seat to anyone (r5080630882): a registration has handed it over already.
            if (Take(id) is not null) { gate.LaunchFinished(principal, request.Request); }
            lock (unconfirmed) { handoffs.Remove(id); }
            Save(() => store.Launched(key, session));
        }
        else if (result.Outcome is LaunchOutcome.Busy or LaunchOutcome.Refused)
        {
            lock (unconfirmed) { handoffs.Remove(id); }
            if (Take(id) is not null) { gate.LaunchFinished(principal, request.Request); }
            Save(() => store.Refuse(key, result.Outcome == LaunchOutcome.Busy ? "busy" : result.Code is { } code
                && (code == "queue-full" || KeptCodes.Contains(code, StringComparer.Ordinal)) ? code
                // A fleet launch keeps its receipt's code, so a repeat is told the same one: an ungranted launch has no counter row to tell it from.
                : fleet is not null && FleetGrantLaunch.Reason(result) is var told && told.Length <= 64 && told.All(c => char.IsAsciiLetter(c) || c == '-')
                    ? told : "refused"));
            try { LocalApi.AuditRefusal(principal, caller.Chain, LaunchProtocol.Launch, data, audit, result.Reason ?? "the launch service refused", refusals); }
            catch (InvalidOperationException) { }
        }
        // Nothing started for a launch whose start turn never came (#5551): settled failed with its code, its slot let go.
        else if (result is { Outcome: LaunchOutcome.Failed, Code: "queue-timeout" }) { Finish(id, "queue-timeout", result); }
        // The grant's counter is completed with this same result, as the fleet receipt's own completion will be, so both agree.
        else if (result.Outcome == LaunchOutcome.Failed) { Finish(id, "failed", result); }
        // Unconfirmed holds its slot only while followed. Registration, failure, or the end of following settles it.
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
            record.Finished ? record.ChangedAt + LaunchRequestStore.Retention : null);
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
        if (p.Fleet?.Ungranted != true)
        { try { credentials.LaunchGate.LaunchStarted(p.Principal, p.Request, session, fleet: p.Fleet is not null); } catch (InvalidOperationException) { } }
        Save(() => store!.Launched(p.Key, session));
        HandOff(id, session);
        if (p.Fleet is { } fleet) { fleetGrants!.Finish(fleet, new(LaunchOutcome.Started) { Session = session }); }
    }

    // #10503 S2 (owner ruling A): the seat moves to the session the Chief launched into agents.chiefRole when it binds, once, only while the
    // launcher is still the Chief and the role unchanged, and only after its audit row: the predecessor stops being Chief at that write. It binds
    // the successor's launch-recorded incarnation; with none, it does not move. The config's lock and the seat's own hold the last check and
    // the write together (r5080630915), so a person's change of the role, seat or clear comes wholly before or after it.
    void HandOff(Guid id, string session)
    {
        (AgentCredential From, string Principal, string Role) h;
        lock (unconfirmed) { if (!handoffs.Remove(id, out h)) { return; } }
        AgentAuditEntry Row(string outcome) => new("local", id.ToString("D"), h.Principal, h.From.Chain, "fleet.chief.handoff", session, outcome, h.From.Session);
        var moved = false;
        try
        {
            using var held = HostConfigFile.Lock(folder);
            var (settings, problem) = HostSettings.Load(folder);
            moved = problem is null && settings.Agents.ChiefRole == h.Role && SeatProcess?.Invoke(session) is { StartedAt: { } started } process
                && audit.Append(Row("attempted"))
                && ChiefSeat.Write(folder, new(ChiefSeat.Version, h.Role, session, DateTimeOffset.UtcNow, $"handoff:{h.From.Session}", process.Id, started),
                    still: _ => IsChief?.Invoke(h.From) == true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        audit.Append(Row(moved ? "done" : "refused"));
        Write(Log, $"chief handoff to {session}: {(moved ? "done" : "refused; the seat is unchanged")}");
    }

    public void Failed(Guid id) => Finish(id, "failed", new(LaunchOutcome.Failed) { Code = LaunchService.StartFailedCode });
    internal void FollowingEnded(Guid id, string? observed) => Finish(id, "unconfirmed", new(LaunchOutcome.Unconfirmed), observed);

    void Finish(Guid id, string code, LaunchResult result, string? observed = null)
    {
        lock (unconfirmed) { handoffs.Remove(id); }
        if (Take(id) is not { } p) { return; }
        if (observed is not null && p.Fleet?.Ungranted != true)
        { credentials.LaunchGate.LaunchStarted(p.Principal, p.Request, observed, fleet: p.Fleet is not null); }
        else { credentials.LaunchGate.LaunchFinished(p.Principal, p.Request); }
        Save(() => store!.Fail(p.Key, code));
        if (p.Fleet is { } fleet) { fleetGrants!.Finish(fleet, result); }
    }

    // A record write that fails after the launch decided keeps the record as it was; the gate is settled regardless.
    static void Save(Func<bool> move)
    {
        try { move(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    void Pending(Guid id, string principal, string request, string key, FleetLaunchContext? fleet) { lock (unconfirmed) { unconfirmed[id] = (principal, request, key, fleet); } }

    // A grant's launch settles only on its durable terminal row. An ungranted (Phase 1) one also settles on the launcher's own word, which comes
    // after its terminal row's append, so a session that started is launched even when that append failed (#7524: a started launch says started).
    (string Principal, string Request, string Key, FleetLaunchContext? Fleet)? Take(Guid id, bool unverifiedRegistration = false)
    {
        lock (unconfirmed)
        {
            if (!unconfirmed.TryGetValue(id, out var p) || unverifiedRegistration && p.Fleet is { Ungranted: false }) { return null; }
            unconfirmed.Remove(id);
            return p;
        }
    }

    // A launch service refusal's fixed code, kept on the request's record so a repeat of it is told the same code.
    static readonly string[] KeptCodes = [LaunchService.StartFailedCode, LaunchService.CredentialCode, LaunchService.KillSwitchCode,
        LaunchService.WorkspaceCode, LaunchService.WorkspaceUnknownCode, LaunchService.BadArgumentCode, LaunchService.CopilotAccountCode];
    // #7799: an unfinished record this host is still queueing, starting or following is said to be starting, so a caller follows it
    // by its id instead of launching again under a new one. One left launching by a restart reads failed ("restarted") on load.
    LaunchResult Told(LaunchRequestRecord r, Guid id)
    {
        bool live;
        lock (unconfirmed) { live = unconfirmed.ContainsKey(id); }
        return !r.Finished && live
            ? new(LaunchOutcome.Unconfirmed, "starting: this request is still starting on this machine; it is not launched again, so follow it by this request id")
            { Code = LaunchService.StartingCode }
            : Told(r);
    }
    static LaunchResult Told(LaunchRequestRecord r) => r.State switch
    {
        LaunchRequestState.Launched => new(LaunchOutcome.Started) { Session = r.Session },
        LaunchRequestState.Refused when r.Code == "queue-full" => new(LaunchOutcome.Refused, "queue-full") { Code = "queue-full" },
        LaunchRequestState.Refused when r.Code is { } kept && KeptCodes.Contains(kept, StringComparer.Ordinal)
            => new(LaunchOutcome.Refused, kept) { Code = kept },
        // A fleet launch's receipt code, told as the reason FleetGrantLaunch.Reason reads back.
        LaunchRequestState.Refused when r.Code is { } told && told is not ("refused" or "busy") => new(LaunchOutcome.Refused, told),
        LaunchRequestState.Refused => new(r.Code == "busy" ? LaunchOutcome.Busy : LaunchOutcome.Refused, "this request was refused already; it is not launched again"),
        // Its start turn never came, so nothing started: not unconfirmed (#5551).
        LaunchRequestState.Failed when r.Code == "queue-timeout" => new(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" },
        LaunchRequestState.Failed when r.Code == "failed" => new(LaunchOutcome.Failed, "this request failed already; it is not launched again"),
        _ => new(LaunchOutcome.Unconfirmed, "whether this request started is not known; it is not launched again, so check the machine"),
    };

    InvalidOperationException Refused(AgentCredential caller, JsonElement data, string why)
    {
        LocalApi.AuditRefusal(credentials.PrincipalOf(caller), caller.Chain, LaunchProtocol.Launch, data, audit, why, refusals);
        return new InvalidOperationException($"refused: {why}");
    }
}
