using System.Collections.Immutable;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SeatRole = null);
public sealed record FleetLaunchReceipt(Guid Request, Guid Grant, long Generation, LaunchResult Result, string? Permissions,
    bool Registered, GrantUsage? Usage, GrantCaps? Caps, string? Reason = null)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Target { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? PlacementReason { get; init; }
    // "pending": an ungranted session started and registered, but its process-bound audit row is not proven yet.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Audit { get; init; }
}
internal sealed record FleetLaunchContext(FleetLaunchInput Input, GrantSubject Subject, string Binding,
    GrantDocument? Grant = null, LaunchRequest? Request = null, LaunchOptions? Offered = null, FleetLaunchReceipt? Replay = null,
    GrantCaps? Caps = null)
{
    public bool Admitted, Starting;
    // Phase 1 (#6382): no grant named; admitted only while agents.restrictions is off, with no grant counters.
    public bool Ungranted => Input.Grant == Guid.Empty;
}
// Field names the offending launch field or flag of a bad-argument refusal, when one is known.
internal sealed class FleetLaunchDenied(string reason, string? field = null) : InvalidOperationException(reason)
{
    public string? Field { get; } = field is { Length: > 0 and <= 40 } && field.TrimStart('-').Length > 0
        && field.TrimStart('-').All(char.IsAsciiLetterOrDigit) ? field : null;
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
    // A bad launch is refused bad-argument naming its first offending field, never with a serializer's own text.
    internal static FleetLaunchInput Parse(JsonElement data)
    {
        static FleetLaunchDenied Bad(string field) => new("bad-argument", field);
        if (data.ValueKind != JsonValueKind.Object || ProtocolJson.ByteCount(data) > LaunchProtocol.MaxRequest) { throw Bad("launch"); }
        if (data.EnumerateObject().GroupBy(p => p.Name).FirstOrDefault(g => g.Count() != 1) is { } twice) { throw Bad(twice.Key); }
        if (Required.FirstOrDefault(name => !data.TryGetProperty(name, out _)) is { } absent) { throw Bad(absent); }
        FleetLaunchInput? input;
        try { input = data.Deserialize<FleetLaunchInput>(Json); }
        catch (JsonException e) { throw Bad(e.Path is ['$', '.', .. var rest] ? rest.Split('.', '[')[0] : "launch"); }
        if (input is null) { throw Bad("launch"); }
        var field = input.Version != 1 ? "version" : input.Request == Guid.Empty ? "request"
            : input.WatchUntil is not null && input.Grant != Guid.Empty ? "watchUntil"
            : string.IsNullOrWhiteSpace(input.Name) ? "name" : string.IsNullOrWhiteSpace(input.Workspace) ? "workspace"
            : !LaunchProtocol.Agents.Contains(input.Agent, StringComparer.Ordinal) ? "agent"
            : input.Permissions is not (null or "ask" or "allowAll") ? "permissions"
            : input.Model is not null && !LaunchProtocol.IsTuning(input.Model) ? "model"
            : input.Effort is not null && !LaunchProtocol.IsTuning(input.Effort) ? "effort"
            : input.Context is not null && !LaunchProtocol.IsTuning(input.Context) ? "context"
            : input.LaunchProfile is not null && !Identity.IsValidProfile(input.LaunchProfile) ? "launchProfile"
            : input.DisplayRole is not null && DisplayRoles.Known(input.DisplayRole) is null ? "displayRole"
            : input.SeatRole is not null && (!LaunchProtocol.IsRole(input.SeatRole) || input.DisplayRole is null) ? "seatRole"
            : LaunchProtocol.Check(new LaunchRequest { Request = input.Request.ToString("D"),
                Claim = input.Claim, DisplayRole = input.DisplayRole }) is not null ? "claim"
            : LaunchProtocol.CheckEndWhenIdle(new LaunchRequest { Request = input.Request.ToString("D"),
                EndWhenIdle = input.EndWhenIdle, DisplayRole = input.DisplayRole }) is not null ? "endWhenIdle" : null;
        return field is null ? input : throw Bad(field);
    }
    internal Task<FleetLaunchContext> PrepareAsync(AgentCredential caller, FleetLaunchInput input) =>
        PrepareAsync(Subject(credentials, account() ?? "", device, caller, input.Grant == Guid.Empty
            && (input.WatchUntil is not null || HostSettings.RestrictionsOff(folder))), caller.Session, input);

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

    async Task<FleetLaunchContext> PrepareAsync(GrantSubject subject, string session, FleetLaunchInput input)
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
                Workspace = input.Workspace, FleetName = input.Name, Model = input.Model, Effort = input.Effort, Context = input.Context,
                Profile = input.Agent == "agency" ? input.LaunchProfile : null, Permissions = input.Permissions ?? "ask", Prompt = input.Prompt,
                DisplayRole = input.DisplayRole, Claim = input.Claim, EndWhenIdle = input.EndWhenIdle, QueueDeadline = input.QueueDeadline,
                FollowingDeadline = input.FollowingDeadline, SeatRole = input.SeatRole, SeatClass = input.SeatRole is null ? null : input.DisplayRole } };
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
            SeatRole = input.SeatRole, SeatClass = input.SeatRole is null ? null : input.DisplayRole } };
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
        if (problem is not null || settings.SectionProblems.Any()) { throw new FleetLaunchDenied("policy"); }
        if (settings.ReadOnly || !settings.Launch.Enabled || !settings.Agents.Enabled || !settings.Agents.LaunchEnabled)
        { throw new FleetLaunchDenied("kill-switch"); }
        if (context.Ungranted && settings.Agents.Restrictions) { throw new FleetLaunchDenied("grant-missing"); }
        // With no grant the own-account boundary is the remaining fence: the host must still be signed in to the account it prepared under.
        if (context.Ungranted && (account() is not { Length: > 0 } current || current != context.Subject.Account)) { throw new FleetLaunchDenied("policy"); }
        // Under 1 GiB free on the profile's disk (agent-launch-scope.md section 11); free space that cannot be read allows the launch.
        if ((disk ?? credentials.FleetGrant.Disk).Refusal() is not null) { throw new FleetLaunchDenied("diskLow"); }
        var inbound = settings.Agents.InboundLocal.Launch;
        if (context.Offered!.Agents.All(a => a.Id != input.Agent)
            || !context.Ungranted && (inbound is null || !inbound.Agents.Contains(input.Agent))
            // allowAll stays the owner's explicit opt-in even with restrictions off.
            || context.Ungranted && input.Permissions == "allowAll" && inbound?.AllowAllLaunch != true
            || context.Ungranted && input.Agent == "agency" && input.LaunchProfile is { } profile
                && inbound?.Profiles.Contains(profile, StringComparer.Ordinal) != true
            || settings.Agents.Excludes(session)
            || settings.Agents.ExcludedWorkspaces.Contains(input.Workspace)) { throw new FleetLaunchDenied("scope"); }
        if (input.Target is not null && input.Target != device && input.Target != "agent_bridge_" + device[..16])
        { throw new FleetLaunchDenied("target-offline"); }
        return settings;
    }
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
            return launcher.FleetConfig is { } config ? credentials.FleetGrant.CheckUngrantedDispatch(config, context.Request!) : "policy";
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
            // A session that started answers started (Phase 1). Only the process-bound terminal audit row the granted path requires
            // tracks it here for an early slot release; without that proof the receipt says the audit is pending and the host log
            // names the missing check, but the start is never called unconfirmed. Its slot still frees when the session ends.
            var principal = Principal(context.Subject);
            var sourceRequest = AgentPipeLaunch.LaunchId(principal, context.Input.Request.ToString("D")).ToString("D");
            string? missing = null;
            var started = result is { Outcome: LaunchOutcome.Started, Session: not null };
            var target = started ? GateLaunchAudit.Started(folder, sourceRequest, principal, GateLaunchAudit.Ungranted, result.Session, code => missing = code) : null;
            if (target is not null) { lock (workers) { workers[target.Session] = target.ProcessInstance; } }
            else if (started)
            { HostLog.Write($"fleet launch {context.Input.Request.ToString("N")[..8]}: started session {Short(result.Session!)}; audit proof pending ({missing ?? "unknown"})"); }
            if (!started && result.Outcome == LaunchOutcome.Started) { return Receipt(context, new(LaunchOutcome.Unconfirmed), null, "audit-unavailable"); }
            return new(context.Input.Request, Guid.Empty, 0, result, started ? result.Launched?.Permissions ?? context.Request?.Permissions : null,
                started, null, null, started ? null : Reason(result)) { Audit = started && target is null ? "pending" : null };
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
        return recorded.Problem == GrantCounterProblem.Duplicate ? Recorded(context, recorded) : Receipt(context, result, null, Reason(result));
    }
    static string Short(string session) => session.Length > 8 ? session[..8] : session;
    FleetLaunchReceipt Recorded(FleetLaunchContext context, GrantCounterResult record)
    {
        var row = record.Reservation!;
        if (row.Caps is null) { return new(context.Input.Request, row.Grant, row.Generation,
            new(row.Outcome switch { GrantLaunchOutcome.Refused => LaunchOutcome.Refused,
                GrantLaunchOutcome.Failed => LaunchOutcome.Failed, _ => LaunchOutcome.Unconfirmed }),
            null, false, null, null, "policy"); }
        var outcome = row.Outcome switch { GrantLaunchOutcome.Started => LaunchOutcome.Started, GrantLaunchOutcome.Refused => LaunchOutcome.Refused,
            GrantLaunchOutcome.Failed => LaunchOutcome.Failed, _ => LaunchOutcome.Unconfirmed };
        return new(context.Input.Request, row.Grant, row.Generation, new(outcome) { Session = row.Target?.Session },
            row.Permissions, row.Target is not null && row.Permissions is "ask" or "allowAll", record.Usage, row.Caps, row.Reason);
    }
    internal static FleetLaunchReceipt Receipt(FleetLaunchContext? context, LaunchResult result, FleetLaunchInput? input, string? reason) =>
        new((input ?? context?.Input)?.Request ?? Guid.Empty, (input ?? context?.Input)?.Grant ?? Guid.Empty, context?.Grant?.Generation ?? 0,
            result, null, false, null, context?.Caps, reason);
    internal static string Reason(LaunchResult result) => result.Reason is "scope" or "policy" or "kill-switch" or "diskLow" or "queue-full" or "queue-timeout"
        or "caller-ended" or "unavailable" or "workspace" ? result.Reason
        : result.Reason is { } reason && reason.StartsWith("grant-", StringComparison.Ordinal) ? reason
        : result.Reason?.Contains("audit", StringComparison.OrdinalIgnoreCase) == true ? "audit-unavailable"
        : result.Reason?.Contains("fleetName", StringComparison.Ordinal) == true ? "name-gate" : "policy";
    static string CounterReason(GrantCounterResult result) => result.Problem switch
    { GrantCounterProblem.Full => "duplicate-store-full", GrantCounterProblem.Binding => "duplicate-id",
        GrantCounterProblem.Hourly or GrantCounterProblem.Daily or GrantCounterProblem.Live => "grant-exhausted",
        GrantCounterProblem.Clock => "grant-expired", _ => StoreReason(result.StoreProblem) };
    internal GrantSubject RemoteSubject(GrantSubject s) => account() is { Length: > 0 } mine && s.Account == mine && s.SourceHost != device
        && s.SourceHost.Length == 32 && s.SourceHost.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && !string.IsNullOrWhiteSpace(s.Session) && !string.IsNullOrWhiteSpace(s.Credential) && s.ProcessInstance.Pid > 0
        ? s : throw new FleetLaunchDenied("policy");
    // A local subject keeps the credential-store principal; a remote one is keyed by its own source host.
    string Principal(GrantSubject s) => s.SourceHost == device ? credentials.SessionPrincipal(s.Session)
        : AgentProtocol.Principal(s.SourceHost, s.Session);
    internal static GrantSubject Subject(AgentCredentials credentials, string account, string device, AgentCredential caller, bool ungranted = false)
    {
        if (!credentials.IsLive(caller) || caller.Kind != "session" || !ungranted && (caller.Scope != AgentProtocol.ScopeReadReplyLaunch
            || caller.Depth != 0 || caller.LaunchId == AgentCredentials.AdoptedLaunch)) { throw new FleetLaunchDenied("policy"); }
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
