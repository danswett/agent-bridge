using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Blueprint.Briefs;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record FleetLaunchInput(int Version, Guid Request, Guid Grant, string Name, string Workspace, string Agent,
    string? Target = null, string? Model = null, string? LaunchProfile = null, string? Effort = null, string? Context = null,
    string? Permissions = null, bool Isolated = false, string? Prompt = null, string? DisplayRole = null,
    string? Claim = null, bool? EndWhenIdle = null, DateTimeOffset? QueueDeadline = null, DateTimeOffset? FollowingDeadline = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? WatchUntil = null,
    // The catalog role whose seat the target opens for the session (RoleSeatLaunchHook); its kind travels as DisplayRole.
    // Omitted when null, so a launch without one binds and serializes exactly as before.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SeatRole = null,
    // A headless Copilot worker (docs/design/session-adoption.md section 4): ungranted, plain workspace only. Omitted when null.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Headless = null,
    // A stored session to reopen in its own folder (owner, Dec 15, Phase 1): ungranted only; no workspace, fleet name, role or end-when-idle.
    // Refused only while it is live. Omitted when null, so a launch without one binds and serializes exactly as before.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Resume = null,
    // The exact full session id this launch replaces, recorded on the roster; never a name, and never with resume. Omitted when null.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Replaces = null,
    // #9062 B2d: the committed work claim's ids, only with a claim (LaunchProtocol.Check); recorded with the launch for B2c to bind. Omitted when null.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LaunchAssignment? Assignment = null,
    // shared-launch-brief.md T2: the structured role and provider the prompt's standing brief was composed from, and its digest.
    // The prompt is taken as bound (LaunchBrief.Receive), never composed again. Omitted when null, so a launch without one binds as before.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LaunchBriefDigest? Brief = null);
public sealed record LaunchBriefDigest(string Role, string Provider, string Digest);
public sealed record FleetLaunchReceipt(Guid Request, Guid Grant, long Generation, LaunchResult Result, string? Permissions,
    bool Registered, GrantUsage? Usage, GrantCaps? Caps, string? Reason = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Target { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PlacementReason { get; init; }
}
internal sealed record FleetLaunchContext(FleetLaunchInput Input, GrantSubject Subject, string Binding,
    GrantDocument? Grant = null, LaunchRequest? Request = null, LaunchOptions? Offered = null, FleetLaunchReceipt? Replay = null,
    GrantCaps? Caps = null)
{
    public bool Admitted, Starting;
    // Phase 1 (#6382): no grant named; admitted only while agents.restrictions is off, with no grant counters.
    public bool Ungranted => Input.Grant == Guid.Empty;
}
// The message is the fixed wire code; Detail, when set, is a fixed host-side cause for this host's log only, never sent or audited.
// Field names the offending launch field or flag of a bad-argument refusal when one is known. It can come from remote JSON, so only a short
// ASCII alphanumeric name (after any leading dashes) is kept.
internal sealed class FleetLaunchDenied(string reason, string? detail = null, string? field = null) : InvalidOperationException(reason)
{
    public string? Detail { get; } = detail;
    public string? Field { get; } = field is { Length: > 0 and <= 40 } && field.TrimStart('-') is { Length: > 0 } bare
        && bare.All(char.IsAsciiLetterOrDigit) ? field : null;
}

public sealed class FleetGrantLaunch(string folder, P256KeyPair key, Func<string?> account, string device,
    AgentCredentials credentials, ISessionLauncher launcher, ProfileDisk? disk = null, Func<int, GrantProcessObservation>? inspect = null)
{
    readonly GrantStore store = new(folder, key, new(folder), new([], [], [], [], [], [], [], []));
    readonly GrantCounters counters = new(new(folder, key, new(folder), new([], [], [], [], [], [], [], [])));
    readonly Func<int, GrantProcessObservation> observe = inspect ?? Observe;
    // #6392: ungranted workers have no grant counters, so their live slots free here, on the same exit or pid-reuse proof Reconcile uses.
    readonly Dictionary<string, ProcessInstance> workers = [];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    { PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true };

    internal static bool Ungranted(FleetLaunchInput input) => input.Grant == Guid.Empty;
    internal string Device => device;
    // Fixed-word lines only: request and session ids and the name of the audit check that failed.
    public Action<string>? Log { get; init; }
    // The wire keeps times to the millisecond, but the subject digest signs ticks, so a stated subject carries its start as ticks.
    internal sealed record StatedSubject(string Account, string SourceHost, string Session, string Credential, int Pid, long StartedTicks)
    {
        internal static StatedSubject Of(GrantSubject s) =>
            new(s.Account, s.SourceHost, s.Session, s.Credential, s.ProcessInstance.Pid, s.ProcessInstance.StartedAt.UtcTicks);
    }
    internal static GrantSubject? Stated(JsonElement data)
    {
        try
        {
            return data.ValueKind == JsonValueKind.Object && data.TryGetProperty("subject", out var j) && j.ValueKind == JsonValueKind.Object
                && j.Deserialize<StatedSubject>(Json) is { StartedTicks: > 0 } s && s.StartedTicks <= DateTimeOffset.MaxValue.UtcTicks
                ? new(s.Account, s.SourceHost, s.Session, s.Credential, new(s.Pid, new DateTimeOffset(s.StartedTicks, TimeSpan.Zero))) : null;
        }
        catch (JsonException) { return null; }
    }

    // A request that does not parse is left to the local path, which refuses and audits it.
    internal static FleetLaunchInput? TryParse(JsonElement data)
    {
        try { return Parse(data); }
        catch (Exception e) when (e is FleetLaunchDenied or JsonException) { return null; }
    }

    static readonly string[] Required = ["version", "request", "grant", "name", "workspace", "agent"];
    // A bad launch is refused bad-argument naming its first offending field (FleetLaunchDenied.Field), never with a serializer's own text.
    internal static FleetLaunchInput Parse(JsonElement data)
    {
        static FleetLaunchDenied Bad(string field) => new("bad-argument", field: field);
        if (data.ValueKind != JsonValueKind.Object || ProtocolJson.ByteCount(data) > LaunchProtocol.MaxRequest) { throw Bad("launch"); }
        if (data.EnumerateObject().GroupBy(p => p.Name).FirstOrDefault(g => g.Count() != 1) is { } twice) { throw Bad(twice.Key); }
        if (Required.FirstOrDefault(name => !data.TryGetProperty(name, out _)) is { } absent) { throw Bad(absent); }
        FleetLaunchInput? input;
        try { input = data.Deserialize<FleetLaunchInput>(Json); }
        catch (JsonException e) { throw Bad(e.Path is ['$', '.', .. var rest] ? rest.Split('.', '[')[0] : "launch"); }
        return input is null ? throw Bad("launch") : Invalid(input) is { } field ? throw Bad(field) : input;
    }

    // The first field of a parsed launch that breaks a rule, or null.
    static string? Invalid(FleetLaunchInput input)
    {
        if (input.Version != 1) { return "version"; }
        if (input.Request == Guid.Empty) { return "request"; }
        if (input.WatchUntil is not null && input.Grant != Guid.Empty) { return "watchUntil"; }
        if (string.IsNullOrWhiteSpace(input.Name)) { return "name"; }
        if (input.Workspace is null || input.Resume is null && string.IsNullOrWhiteSpace(input.Workspace)) { return "workspace"; }
        // A resume reopens a stored session as it was, so any member it cannot carry refuses the resume itself; headless may ask
        // for a headless resume (#8257).
        if (input.Resume is { } resume && (resume.Length is 0 or > 128 || resume.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            || input.Grant != Guid.Empty || !string.IsNullOrEmpty(input.Workspace) || input.Isolated
            || input.DisplayRole is not null || input.SeatRole is not null || input.EndWhenIdle is not null || input.Claim is not null
            || input.Brief is not null)) // shared-launch-brief.md: a resume is not a new assignment
        { return "resume"; }
        if (!LaunchProtocol.Agents.Contains(input.Agent, StringComparer.Ordinal)) { return "agent"; }
        if (input.Permissions is not (null or "ask" or "allowAll")) { return "permissions"; }
        if (input.Model is not null && !LaunchProtocol.IsTuning(input.Model)) { return "model"; }
        if (input.Effort is not null && !LaunchProtocol.IsTuning(input.Effort)) { return "effort"; }
        if (input.Context is not null && !LaunchProtocol.IsTuning(input.Context)) { return "context"; }
        if (input.LaunchProfile is not null && !Identity.IsValidProfile(input.LaunchProfile)) { return "launchProfile"; }
        if (input.Replaces is not null && (!FleetSessionId.IsCanonical(input.Replaces) || input.Resume is not null)) { return "replaces"; }
        if (input.DisplayRole is not null && DisplayRoles.Known(input.DisplayRole) is null) { return "displayRole"; }
        if (input.SeatRole is not null && (!LaunchProtocol.IsRole(input.SeatRole) || input.DisplayRole is null)) { return "seatRole"; }
        // true asks for headless (unset: the host decides, headless by default for this route); false is typed (--typed). An effort or
        // context goes with either (#8288 headless parity: the keeper's runtime applies them).
        if (input.Headless == true && (input.Grant != Guid.Empty || input.Agent != "copilot" || input.Isolated)) { return "headless"; }
        if (LaunchProtocol.Check(new LaunchRequest { Request = input.Request.ToString("D"), Claim = input.Claim, DisplayRole = input.DisplayRole }) is not null)
        { return "claim"; }
        if (input.Assignment is not null && LaunchProtocol.Check(new LaunchRequest { Request = input.Request.ToString("D"), Claim = input.Claim,
            DisplayRole = input.DisplayRole, Assignment = input.Assignment }) is not null) { return "assignment"; }
        // shared-launch-brief.md T2: a composed prompt is received as bound: a known role and provider, and standing text that still
        // matches the digest binding it to that role and provider.
        if (input.Brief is { } brief && (!LaunchBrief.Roles.Contains(brief.Role, StringComparer.Ordinal)
            || !LaunchBrief.Providers.Contains(brief.Provider, StringComparer.Ordinal)
            || input.Prompt is null || LaunchBrief.Receive(input.Prompt, brief.Role, brief.Provider, brief.Digest).Problem is not null))
        { return "brief"; }
        return LaunchProtocol.CheckEndWhenIdle(new LaunchRequest { Request = input.Request.ToString("D"),
            EndWhenIdle = input.EndWhenIdle, DisplayRole = input.DisplayRole }) is not null ? "endWhenIdle" : null;
    }
    internal Task<FleetLaunchContext> PrepareAsync(AgentCredential caller, FleetLaunchInput input) =>
        PrepareAsync(Subject(credentials, account() ?? "", device, caller, input.Grant == Guid.Empty
            && (input.WatchUntil is not null || HostSettings.LaunchRestrictionsOff(folder))), caller.Session, input);

    // G9: a subject another host of this account attested after the receiver verified the signed envelope and own-peer
    // trust. It never reaches a local credential path; a local source host, another account or a malformed tuple refuses.
    internal Task<FleetLaunchContext> PrepareRemoteAsync(GrantSubject subject, FleetLaunchInput input) =>
        PrepareAsync(RemoteSubject(subject), subject.Session, input);

    // The launch payload a request id is bound to; a grantless watch carries the same payload plus its deadline.
    internal static string Bind(FleetLaunchInput input) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(input with { WatchUntil = null }, ProtocolJson.Options)));

    internal void CheckWatch(FleetLaunchContext context, AgentCredential? caller)
    {
        var mine = account();
        if (string.IsNullOrEmpty(mine) || mine != context.Subject.Account || caller is not null && !credentials.IsLive(caller))
        { throw new FleetLaunchDenied("policy"); }
    }

    // Owner S54: a seat launch with no replaces of its own replaces the seat's verified holder, read here, before the new session
    // can claim the seat. No holder, an unreadable seat or the launcher itself records nothing. Null: seats are never read.
    public AgentBridge.Host.Fleet.IRoleSeatClient? Seats { get; init; }
    static readonly TimeSpan SeatReadTimeout = TimeSpan.FromSeconds(5);

    async Task<FleetLaunchContext> PrepareAsync(GrantSubject subject, string session, FleetLaunchInput input)
    {
        var context = await PrepareCoreAsync(subject, session, input);
        return input.WatchUntil is null && context.Request is { SeatRole: { } role, Replaces: null } request
            && await SeatHolderAsync(role) is { } holder && !string.Equals(holder, session, StringComparison.OrdinalIgnoreCase)
            ? context with { Request = request with { Replaces = holder } } : context;
    }

    async Task<string?> SeatHolderAsync(string role)
    {
        if (Seats is null) { return null; }
        using var timeout = new CancellationTokenSource(SeatReadTimeout);
        try { return (await Seats.ReadAsync(role, timeout.Token)).Verified is { } id && FleetSessionId.IsCanonical(id) ? id : null; }
        catch (Exception e) when (e is not OutOfMemoryException) { return null; }
    }

    async Task<FleetLaunchContext> PrepareCoreAsync(GrantSubject subject, string session, FleetLaunchInput input)
    {
        var context = new FleetLaunchContext(input, subject, Bind(input));
        if (input.WatchUntil is null) { ReleaseEndedWorkers(); }
        if (context.Ungranted)
        {
            if (input.WatchUntil is not null) { CheckWatch(context, null); }
            else
            {
                context = context with { Offered = await launcher.OptionsAsync() };
                Admission(context, session);
            }
            return context with { Request = new LaunchRequest { Request = input.Request.ToString("D"), Agent = input.Agent,
                Workspace = input.Resume is null ? input.Workspace : null, FleetName = input.Resume is null ? input.Name : null, Resume = input.Resume,
                Model = input.Model, Effort = input.Effort, Context = input.Context,
                Profile = input.Agent == "agency" ? input.LaunchProfile : null, Permissions = input.Permissions ?? "ask", Prompt = input.Prompt,
                DisplayRole = input.DisplayRole, Claim = input.Claim, EndWhenIdle = input.EndWhenIdle, QueueDeadline = input.QueueDeadline,
                FollowingDeadline = input.FollowingDeadline, SeatRole = input.SeatRole, SeatClass = input.SeatRole is null ? null : input.DisplayRole,
                Headless = input.Headless, Replaces = input.Replaces, Assignment = input.Assignment } };
        }
        var old = counters.Lookup(input.Grant, input.Request, subject, context.Binding);
        if (old.Problem == GrantCounterProblem.Duplicate) { return context with { Replay = Recorded(context, old) }; }
        if (old.Problem == GrantCounterProblem.Binding) { throw new FleetLaunchDenied("duplicate-id"); }
        if (old.Problem != GrantCounterProblem.NotFound) { throw new FleetLaunchDenied(CounterReason(old)); }
        var found = store.TryGetUsable(input.Grant);
        if (!found.Usable) { throw new FleetLaunchDenied(StoreReason(found.Problem)); }
        context = context with { Grant = found.Grant, Offered = await launcher.OptionsAsync() };
        var effective = Evaluate(context, session);
        var reconciled = counters.Reconcile(input.Grant, row =>
        {
            var principal = Principal(row.Subject);
            var sourceRequest = AgentPipeLaunch.LaunchId(principal, row.Request.ToString("D")).ToString("D");
            var known = launcher.LaunchStatuses().SingleOrDefault(s => s.Principal == principal && s.SourceRequest == sourceRequest
                && Guid.TryParse(s.Request, out var request) && request == row.Request);
            return new(known?.Permissions is "ask" or "allowAll" && known.Session is { } id
                ? GateLaunchAudit.Started(folder, sourceRequest, principal, row.Grant.ToString("D"), id) : null, Permissions: known?.Permissions);
        }, Observe, ended: session => credentials.LaunchGate.SessionEnded(session));
        if (!reconciled.Accepted) { throw new FleetLaunchDenied(CounterReason(reconciled)); }
        return context with { Caps = effective.Caps, Request = new LaunchRequest { Request = input.Request.ToString("D"), Agent = input.Agent,
            Workspace = input.Workspace, FleetName = input.Name, Model = effective.Model, Effort = effective.Effort,
            Context = effective.Context, Profile = input.Agent == "agency" ? effective.Profile : null,
            Permissions = effective.Permission, Prompt = input.Prompt, DisplayRole = input.DisplayRole, Claim = input.Claim,
            EndWhenIdle = input.EndWhenIdle, QueueDeadline = input.QueueDeadline, FollowingDeadline = input.FollowingDeadline,
            SeatRole = input.SeatRole, SeatClass = input.SeatRole is null ? null : input.DisplayRole, Replaces = input.Replaces,
            Assignment = input.Assignment } };
    }
    // Unknown or the same live process keeps the slot; an unconfirmed start was never tracked, so it never frees one.
    void ReleaseEndedWorkers()
    {
        KeyValuePair<string, ProcessInstance>[] tracked;
        lock (workers) { tracked = [.. workers]; }
        foreach (var (session, process) in tracked)
        {
            var seen = observe(process.Pid);
            if (seen.Status != GrantProcessStatus.Exited && (seen.Status != GrantProcessStatus.Live || seen.Instance == process)) { continue; }
            credentials.LaunchGate.SessionEnded(session);
            lock (workers) { workers.Remove(session); }
        }
    }
    EffectiveLaunch Evaluate(FleetLaunchContext context, string session)
    {
        var input = context.Input;
        var settings = Admission(context, session);
        var inbound = settings.Agents.InboundLocal.Launch!;
        var agent = context.Offered!.Agents.Single(a => a.Id == input.Agent);
        var workspaces = context.Offered.Workspaces.Where(w => w.Isolate == true
            && (inbound.Workspaces.Contains("approved") || inbound.Workspaces.Contains(w.Label))).Select(w => w.Label).ToImmutableArray();
        var scope = new GrantScope([device], workspaces, [input.Agent], [.. agent.Models],
            input.Agent == "agency" ? [.. (agent.Profiles ?? []).Where(inbound.Profiles.Contains)] : ["default"],
            [.. agent.Efforts], [.. agent.Contexts], inbound.AllowAllLaunch ? ["ask", "allowAll"] : ["ask"]);
        var limits = settings.Agents.Limits.Launch;
        var policy = new HostPolicySnapshot(account() ?? "", new(device, Path.GetFileName(folder)), context.Subject, scope,
            new(Math.Min(limits.LaunchesPerOriginPerHour, limits.LaunchesPerMachinePerHour), 5000, limits.LiveAgentLaunched), true, false, inbound.AllowAllLaunch);
        var decision = GrantEvaluator.Evaluate(context.Grant!, policy, new(context.Subject, "launch", device, input.Workspace,
            input.Agent, input.Model, input.LaunchProfile, input.Effort, input.Context, input.Permissions), DateTimeOffset.UtcNow);
        return decision.Launch is { } launch ? launch : throw new FleetLaunchDenied("scope");
    }
    // The checks every fleet launch keeps; the inbound allow-list only while a grant is the authority.
    HostSettings Admission(FleetLaunchContext context, string session)
    {
        var input = context.Input;
        var (settings, problem) = HostSettings.Load(folder);
        // #9067: with restrictions off only a problem that turns launch off refuses; a warning (an unknown key) is said, not enforced.
        if (problem is not null || settings.LaunchProblemsBlocking.Any())
        { throw new FleetLaunchDenied("settings", problem is not null ? "config.json cannot be read" : "config.json has a setting problem (agent-bridge-host config show)"); }
        if (settings.ReadOnly || !settings.Launch.Enabled || !settings.Agents.Enabled || !settings.Agents.LaunchEnabled)
        { throw new FleetLaunchDenied("kill-switch"); }
        if (context.Ungranted && settings.Agents.Restrictions) { throw new FleetLaunchDenied("grant-missing"); }
        // With no grant the own-account boundary is the remaining fence: the host must still be signed in to the account it prepared under.
        if (context.Ungranted && (account() is not { Length: > 0 } current || current != context.Subject.Account))
        { throw new FleetLaunchDenied("account", "this host is not signed in to the launch's account"); }
        // Under 1 GiB free on the profile's disk (agent-launch-scope.md section 11); free space that cannot be read allows the launch.
        if ((disk ?? credentials.FleetGrant.Disk).Refusal() is not null) { throw new FleetLaunchDenied("diskLow"); }
        var inbound = settings.Agents.InboundLocal.Launch;
        if (context.Offered!.Agents.All(a => a.Id != input.Agent)
            || !context.Ungranted && (inbound is null || !inbound.Agents.Contains(input.Agent))
            // #9067 (owner u74): ungranted means restrictions are off, so the allowAll and Agency-profile opt-ins are not enforced.
            || settings.Agents.Excludes(session)
            // The session to resume (owner, Dec 15) is held to the person's exclusions too.
            || input.Resume is { } resumed && settings.Agents.Excludes(resumed)
            || settings.Agents.ExcludedWorkspaces.Contains(input.Workspace)) { throw new FleetLaunchDenied("scope"); }
        if (!Local(input.Target, device)) { throw new FleetLaunchDenied("target-offline"); }
        return settings;
    }
    // No target, this device's id or its node id (fleet-grants-cli.md: "the local node id counts as local").
    internal static bool Local(string? target, string device) =>
        target is null || target == device || target == "agent_bridge_" + device[..16];
    internal string? Check(FleetLaunchContext context, AgentCredential caller) =>
        credentials.IsLive(caller) ? Check(context, caller.Session) : "policy";
    // The source host attested the live agent; there is no local credential to recheck for a remote subject.
    internal string? CheckRemote(FleetLaunchContext context) => Check(context, context.Subject.Session);

    string? Check(FleetLaunchContext context, string session)
    {
        if (context.Ungranted)
        {
            try { Admission(context, session); }
            catch (FleetLaunchDenied e) { return e.Message; }
            return launcher.FleetConfig is { } config ? credentials.FleetGrant.CheckUngrantedDispatch(config, context.Request!) : "unavailable";
        }
        var latest = store.TryGetUsable(context.Input.Grant, context.Grant!.Generation);
        if (!latest.Usable) { return StoreReason(latest.Problem); }
        try
        {
            var effective = Evaluate(context with { Grant = latest.Grant }, session);
            var recorded = counters.Lookup(context.Input.Grant, context.Input.Request, context.Subject, context.Binding);
            if (recorded.Reservation?.Caps is not { } snapshot || recorded.Usage is not { } usage) { return "policy"; }
            var caps = snapshot.Intersect(effective.Caps);
            if (usage.Hourly > caps.Hourly || usage.Daily > caps.Daily || usage.Live > caps.Live) { return "grant-exhausted"; }
            if (effective.Permission != context.Request!.Permissions || effective.Model != context.Request.Model
                || effective.Effort != context.Request.Effort || effective.Context != context.Request.Context
                || context.Input.Agent == "agency" && effective.Profile != context.Request.Profile) { return "scope"; }
            return launcher.FleetConfig is { } running ? credentials.FleetGrant.CheckDispatch(running, context.Request) : "policy";
        }
        catch (FleetLaunchDenied e) { return e.Message; }
    }
    internal void Admit(FleetLaunchContext context)
    {
        if (context.Ungranted) { return; }
        var result = counters.Reserve(context.Input.Grant, context.Grant!.Generation, context.Input.Request,
            context.Subject, context.Binding, context.Caps ?? throw new FleetLaunchDenied("policy"));
        if (!result.Accepted) { throw new FleetLaunchDenied(CounterReason(result)); }
        context.Admitted = true;
    }
    internal FleetLaunchReceipt Finish(FleetLaunchContext context, LaunchResult result)
    {
        if (context.Ungranted)
        {
            // Registered only on the same process-bound terminal audit row the granted path requires; an unresolved process is not proven.
            var principal = Principal(context.Subject);
            var sourceRequest = AgentPipeLaunch.LaunchId(principal, context.Input.Request.ToString("D")).ToString("D");
            StopTarget? target = null;
            string? failed = null;
            if (result is { Outcome: LaunchOutcome.Started, Session: { } id })
            {
                try { target = GateLaunchAudit.Started(folder, sourceRequest, principal, GateLaunchAudit.Ungranted, id, out failed); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or TimeoutException)
                { failed = e.GetType().Name; }
            }
            var started = target is not null;
            if (target is not null) { lock (workers) { workers[target.Session] = target.ProcessInstance; } }
            var permissions = result.Launched?.Permissions ?? context.Request?.Permissions;
            // #7524 (owner: a started launch always says started): with no grant, a proof that fails after the session started is
            // a note on a started receipt, never a refusal or an unconfirmed answer. The session is not relaunched or ended.
            if (!started && result is { Outcome: LaunchOutcome.Started, Session: { } pending } && permissions is not null)
            {
                Log?.Invoke($"fleet launch: started without its audit proof (check={failed ?? "none"}); request={sourceRequest} session={pending}; reported started, audit pending");
                return new(context.Input.Request, Guid.Empty, 0, result, permissions, true, null, null, AuditPending);
            }
            if (!started && result.Outcome == LaunchOutcome.Started) { return Receipt(context, new(LaunchOutcome.Unconfirmed), null, "audit-unavailable"); }
            return new(context.Input.Request, Guid.Empty, 0, result, started ? permissions : null,
                started, null, null, started ? null : Reason(result));
        }
        if (context.Admitted)
        {
            GrantCounterResult moved;
            var principal = Principal(context.Subject);
            var sourceRequest = AgentPipeLaunch.LaunchId(principal, context.Input.Request.ToString("D")).ToString("D");
            if (result.Outcome == LaunchOutcome.Started && result.Session is { } id
                && GateLaunchAudit.Started(folder, sourceRequest, principal, context.Input.Grant.ToString("D"), id) is { } target
                && (result.Launched?.Permissions ?? launcher.LaunchStatuses().FirstOrDefault(s => s.Session == id)?.Permissions) is { } used && used == context.Request!.Permissions)
            { moved = counters.Commit(context.Input.Request, target, used); }
            else if (result.Outcome is LaunchOutcome.Refused or LaunchOutcome.Failed or LaunchOutcome.Busy)
            { moved = counters.Complete(context.Input.Request, result.Outcome == LaunchOutcome.Failed ? GrantLaunchOutcome.Failed : GrantLaunchOutcome.Refused, Reason(result)); }
            else { moved = counters.Abandon(context.Input.Request, false); }
            if (!moved.Accepted) { return Receipt(context, new(LaunchOutcome.Unconfirmed), null, "audit-unavailable"); }
        }
        var recorded = counters.Lookup(context.Input.Grant, context.Input.Request, context.Subject, context.Binding);
        return recorded.Problem == GrantCounterProblem.Duplicate ? Recorded(context, recorded, result) : Receipt(context, result, null, Reason(result));
    }
    // #9088: only the first answer carries the live result's validated cause; a replay (no live result) is told the kept code only.
    FleetLaunchReceipt Recorded(FleetLaunchContext context, GrantCounterResult record, LaunchResult? live = null)
    {
        var row = record.Reservation!;
        var outcome = row.Outcome switch { GrantLaunchOutcome.Started => LaunchOutcome.Started, GrantLaunchOutcome.Refused => LaunchOutcome.Refused,
            GrantLaunchOutcome.Failed => LaunchOutcome.Failed, _ => LaunchOutcome.Unconfirmed };
        var reason = row.Caps is null ? "policy" : row.Reason;
        return new(context.Input.Request, row.Grant, row.Generation,
            new(outcome, live is null ? null : FleetLaunchCommands.Detail(reason, live.Reason)) { Session = row.Target?.Session },
            row.Permissions, row.Target is not null && row.Permissions is "ask" or "allowAll", record.Usage, row.Caps, reason);
    }
    // On a registered (started) receipt, this reason is a note: the start's audit proof could not be read; the launch is not refused.
    internal const string AuditPending = "audit-unavailable";
    internal static FleetLaunchReceipt Receipt(FleetLaunchContext? context, LaunchResult result, FleetLaunchInput? input, string? reason) =>
        new((input ?? context?.Input)?.Request ?? Guid.Empty, (input ?? context?.Input)?.Grant ?? Guid.Empty, context?.Grant?.Generation ?? 0,
            result, null, false, null, context?.Caps, reason);
    // "policy" is only a refusal's code: the launch service's own fixed code is carried as it is, a busy result with no code is
    // "busy", a failed one (nothing is running) "start-failed", and an unconfirmed result with no fixed code is "unconfirmed".
    internal static string Reason(LaunchResult result) => result.Code is { } code && ServiceCodes.Contains(code, StringComparer.Ordinal) ? code
        : result.Reason is "scope" or "policy" or "settings" or "account" or "kill-switch" or "diskLow" or "queue-full" or "queue-timeout"
        or "caller-ended" or "unavailable" or "workspace" or LaunchService.WorkspaceUnknownCode or "name-gate" ? result.Reason
        : result.Reason is { } reason && reason.StartsWith("grant-", StringComparison.Ordinal) ? reason
        // A failure's or busy result's text can name a folder or label, so it is never searched for "audit" or "fleetName".
        : result.Outcome == LaunchOutcome.Failed ? LaunchService.StartFailedCode
        : result.Outcome == LaunchOutcome.Busy ? LaunchService.BusyCode
        : result.Reason?.Contains("audit", StringComparison.OrdinalIgnoreCase) == true ? "audit-unavailable"
        : result.Reason?.Contains("fleetName", StringComparison.Ordinal) == true ? "name-gate"
        : result.Outcome == LaunchOutcome.Unconfirmed ? "unconfirmed" : "policy";
    static readonly string[] ServiceCodes = [LaunchService.NotReadyCode, LaunchService.NotRegisteredCode, LaunchService.StartingCode,
        LaunchService.StartFailedCode, LaunchService.CredentialCode, LaunchService.KillSwitchCode, LaunchService.WorkspaceCode, LaunchService.WorkspaceUnknownCode, LaunchService.BadArgumentCode,
        LaunchService.CopilotAccountCode];
    static string CounterReason(GrantCounterResult result) => result.Problem switch
    { GrantCounterProblem.Full => "duplicate-store-full", GrantCounterProblem.Binding => "duplicate-id",
        GrantCounterProblem.Hourly or GrantCounterProblem.Daily or GrantCounterProblem.Live => "grant-exhausted",
        GrantCounterProblem.Clock => "grant-expired", _ => StoreReason(result.StoreProblem) };
    internal GrantSubject RemoteSubject(GrantSubject s) => account() is not { Length: > 0 } mine || s.Account != mine
        ? throw new FleetLaunchDenied("account", "the stated subject is not of this host's account")
        : s.SourceHost != device
        && s.SourceHost.Length == 32 && s.SourceHost.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && !string.IsNullOrWhiteSpace(s.Session) && !string.IsNullOrWhiteSpace(s.Credential) && s.ProcessInstance.Pid > 0
        ? s : throw new FleetLaunchDenied("policy", "the stated subject is not a session on another host of this host's account");
    // A local subject keeps the credential-store principal; a remote one is keyed by its own source host.
    string Principal(GrantSubject s) => s.SourceHost == device ? credentials.SessionPrincipal(s.Session)
        : AgentProtocol.Principal(s.SourceHost, s.Session);
    internal static GrantSubject Subject(AgentCredentials credentials, string account, string device, AgentCredential caller, bool ungranted = false)
    {
        if (!credentials.IsLive(caller) || caller.Kind != "session" || !ungranted && (caller.Scope != AgentProtocol.ScopeReadReplyLaunch
            || caller.Depth != 0)) { throw new FleetLaunchDenied("policy"); }
        return new(account, device, caller.Session, caller.Id, new(caller.RootPid, caller.RootStartUtc));
    }
    internal static string StoreReason(GrantStoreProblem problem) => problem switch
    { GrantStoreProblem.NotFound or GrantStoreProblem.Missing => "grant-missing", GrantStoreProblem.Revoked => "grant-revoked",
        GrantStoreProblem.Expired or GrantStoreProblem.NotYetValid => "grant-expired", _ => "audit-unavailable" };
    internal static GrantProcessObservation Observe(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? new(GrantProcessStatus.Exited)
                : new(GrantProcessStatus.Live, new(pid, new DateTimeOffset(process.StartTime.ToUniversalTime())));
        }
        catch (ArgumentException) { return new(GrantProcessStatus.Exited); }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        { return new(GrantProcessStatus.Unknown); }
    }
}
