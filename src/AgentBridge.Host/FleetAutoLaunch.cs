using System.Text.Json;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Core.Load;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public sealed record FleetPlacementQuery(string Workspace, string Agent, string? Model, string? Effort, string? Context,
    string? LaunchProfile = null, string? Permissions = null, bool Ungranted = false);

public sealed class FleetAutoLaunch(IFleetLaunchLink link, AgentCredentials credentials, ILiteMode mode,
    AgentAuditLog audit, LaunchRequestStore? requests, Func<FleetPlacementQuery, CancellationToken, Task<FleetPlacementCandidate>> local,
    Func<AgentCredential, FleetLaunchInput, Task<FleetLaunchReceipt>> dispatch, TimeProvider? clock = null, Action<string>? log = null,
    CancellationToken stopping = default) : IAsyncDisposable
{
    public const string Op = "fleet.placement";
    public IScopedFleetRoster? BuildRoster { get; init; }
    internal string MinimumHostVersion { get; init; } = FleetHostBuild.LocalMinimum;
    readonly TimeProvider time = clock ?? TimeProvider.System;
    readonly AgentLimits probes = new(), attempts = new(readsPerOriginPerMinute: 6);
    readonly LocalApi.RefusalAudits refusals = new(clock ?? TimeProvider.System);
    readonly object discoveryGate = new();
    readonly CancellationTokenSource shutdown = CancellationTokenSource.CreateLinkedTokenSource(stopping);
    Task? localWorker, disposal;
    static readonly FleetLoadLimits Limits = new(100, 0, 1, 15, true);

    internal static bool Offers(FleetPlacementQuery query, LaunchOptions offered, bool available, AgentLaunchGrant? inbound, bool open = false)
    {
        var agent = offered.Agents.SingleOrDefault(a => a.Id == query.Agent);
        return available && offered.Busy is null && agent is not null
            && (query.Permissions is null or "ask" || query.Permissions == "allowAll" && (open || inbound?.AllowAllLaunch == true))
            && (query.Agent == "agency"
                ? (agent.Profiles ?? []).Any(p => (open || inbound?.Profiles.Contains(p) == true) && (query.LaunchProfile is null || query.LaunchProfile == p))
                : query.LaunchProfile is null or "default")
            && (query.Model is null || agent.Models.Contains(query.Model))
            && (query.Effort is null || agent.Efforts.Contains(query.Effort))
            && (query.Context is null || agent.Contexts.Contains(query.Context));
    }

    // Mirrors grantless admission (#6382): with agents.restrictions off the inbound agent and workspace lists do not gate;
    // since #9067 (owner u74) the allowAll and Agency-profile opt-ins do not gate either. Excluded workspaces stay out.
    internal static (bool Agent, bool Workspace) Admits(FleetPlacementQuery query, LaunchOptions offered, bool available, AgentPolicy agents)
    {
        var inbound = agents.InboundLocal.Launch;
        var open = query.Ungranted && !agents.Restrictions;
        return ((open || inbound?.Agents.Contains(query.Agent) == true) && Offers(query, offered, available, inbound, open),
            offered.Workspaces.Any(w => w.Label == query.Workspace && (open || w.Isolate == true)) && !agents.ExcludedWorkspaces.Contains(query.Workspace)
            && (open || inbound is not null && (inbound.Workspaces.Contains("approved") || inbound.Workspaces.Contains(query.Workspace))));
    }

    // #7834: "the fleet changed under this placement" was judged by the snapshot object, and the relay client publishes a new
    // one for every presence message. A phone closing its socket 15 s after its app was hidden therefore refused a launch as
    // target-offline with every host online, and the repeat answered duplicate-id. What a placement depends on is which
    // hosts are present, so that is what is compared; a lost roster, or a host arriving or leaving, still refuses.
    internal static bool SameHosts(PresenceSnapshot chosenFrom, PresenceSnapshot? now)
    {
        static HashSet<string> Hosts(PresenceSnapshot s) => s.Presence.Where(p => p.Kind == "host").Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
        return now is not null && (ReferenceEquals(chosenFrom, now) || Hosts(chosenFrom).SetEquals(Hosts(now)));
    }

    internal static void Restore(LaunchRequestStore? requests)
    {
        foreach (var row in requests?.All().Where(r => !r.Finished) ?? []) { requests!.Fail(row.Id, "unconfirmed"); }
    }

    Task<FleetPlacementCandidate> ProbeLocalAsync(FleetPlacementQuery query, CancellationToken ct)
    {
        lock (discoveryGate)
        {
            if (disposal is not null || shutdown.IsCancellationRequested) { throw new OperationCanceledException("fleet placement stopped"); }
            ct.ThrowIfCancellationRequested();
            if (localWorker is { IsCompleted: false }) { throw new InvalidOperationException("fleet placement discovery busy"); }
            var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, shutdown.Token);
            var token = linked.Token;
            var worker = Task.Run(async () =>
            {
                using (linked)
                {
                    token.ThrowIfCancellationRequested();
                    return await local(query, token);
                }
            });
            localWorker = worker;
            _ = worker.ContinueWith(failed => AgentPipeLaunch.Write(log, $"fleet placement discovery failed: {failed.Exception!.GetBaseException().GetType().Name}"),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            // A cancelled waiter must not release the slot while synchronous discovery is still blocked.
            return worker.WaitAsync(token);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (discoveryGate) { return new(disposal ??= DrainAsync(localWorker)); }
    }

    async Task DrainAsync(Task? worker)
    {
        try
        {
            await shutdown.CancelAsync();
            // Worker faults are observed and logged above, including after its caller timed out.
            if (worker is not null) { await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing); }
        }
        finally { shutdown.Dispose(); }
    }

    public async Task<FleetPlacementCandidate> ProbeAsync(LiteChannel channel, JsonElement data, CancellationToken ct = default)
    {
        if (!mode.On || channel.Untrusted is not null || !probes.CheckRead(channel.PeerId).Allowed)
        { throw new InvalidOperationException("fleet placement probe refused"); }
        var query = data.Deserialize<FleetPlacementQuery>(ProtocolJson.Options);
        if (query is null || !FleetLaunchOffers.IsLabel(query.Workspace) || !LaunchProtocol.Agents.Contains(query.Agent))
        { throw new ArgumentException("invalid placement query"); }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30), time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        var candidate = await ProbeLocalAsync(query, linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        return candidate;
    }

    public async Task<FleetLaunchReceipt> RunAsync(AgentCredential caller, FleetLaunchInput input)
    {
        string? target = null, placement = null;
        var sent = false;
        var reserved = false;
        var key = "auto-" + AgentPipeLaunch.Key(credentials.PrincipalOf(caller), input.Request.ToString("D"))[5..];
        FleetLaunchReceipt Refuse(string reason)
        {
            if (reserved)
            {
                try { requests!.Refuse(key, reason); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log?.Invoke($"fleet placement {input.Request.ToString("N")[..8]}: refused {reason}; its fence was not settled ({e.GetType().Name})"); }
            }
            // Owner (Dec 14): nothing is sent either way, so an unwritten record or refusal row is logged and the refusal keeps its own reason.
            try { LocalApi.AuditRefusal(credentials.PrincipalOf(caller), caller.Chain, LaunchProtocol.Launch,
                JsonSerializer.SerializeToElement(input, ProtocolJson.Options), audit, reason, refusals); }
            catch (InvalidOperationException) { log?.Invoke($"fleet placement {input.Request.ToString("N")[..8]}: refused {reason}; its refusal audit row was not written"); }
            return FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Refused), input, reason)
                with { Target = target, PlacementReason = placement };
        }
        try
        {
            if (disposal is not null || shutdown.IsCancellationRequested) { return Refuse("unavailable"); }
            if (!mode.On) { return Refuse("kill-switch"); }
            FleetGrantLaunch.Subject(credentials, link.Account, link.Self, caller, FleetGrantLaunch.Ungranted(input));
            if (!FleetGrantLaunch.Ungranted(input) && !attempts.CheckRead(credentials.PrincipalOf(caller)).Allowed) { return Refuse("policy"); }
            if (requests is null) { return Refuse("audit-unavailable"); }
            // #9810: the placement keeps the request's review claim, so the claim's own host never judges it as its own.
            var claimed = input.Claim is null ? null : new LaunchRequest { Request = input.Request.ToString("D"), Claim = input.Claim, DisplayRole = input.DisplayRole };
            if (claimed is not null && LaunchProtocol.Check(claimed) is not null) { return Refuse("claim"); }
            // Fence the original auto request before observing targets; a repeat never chooses another host.
            var held = requests.Enqueue(key, JsonSerializer.Serialize(input, ProtocolJson.Options), claimed);
            if (held.Status != EnqueueStatus.Added) { return Refuse("duplicate-id"); }
            reserved = true;
            var account = link.Account;
            var self = link.Self;
            var roster = link.AuthenticatedPresence;
            if (string.IsNullOrWhiteSpace(account) || !Wire.IsDeviceId(self) || roster is null)
            { return Refuse("target-offline"); }
            var query = new FleetPlacementQuery(input.Workspace, input.Agent, input.Model, input.Effort, input.Context,
                input.LaunchProfile, input.Permissions, FleetGrantLaunch.Ungranted(input));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30), time);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, shutdown.Token);
            async Task<Dictionary<string, FleetHostBuild>?> ReadBuilds()
            {
                if (BuildRoster is null) { return null; }
                using var fresh = RegistryReads.Scope(true);
                try
                {
                    var snapshot = await BuildRoster.ReadScopedAsync(deadline.Token);
                    if (snapshot.FleetScope != account) { throw new InvalidOperationException("fleet build roster changed account"); }
                    return (Dictionary<string, FleetHostBuild>)snapshot.CompleteRead(() => snapshot.Machines
                        .ToDictionary(m => m.Id, m => FleetHostBuild.Read(m, MinimumHostVersion, time.GetUtcNow()), StringComparer.Ordinal));
                }
                catch (InvalidOperationException e) when (e.Message.StartsWith("refused: local fleet registry unavailable: ", StringComparison.Ordinal)
                    || e.Message == "refused: local fleet registry update is still being published")
                {
                    AgentPipeLaunch.Write(log, "fleet placement: build registry unavailable; remote builds unknown");
                    return new(StringComparer.Ordinal);
                }
            }
            string? buildWarning = null;
            var reported = new HashSet<string>(StringComparer.Ordinal);
            bool Compatible(string id, Dictionary<string, FleetHostBuild>? builds)
            {
                // The source's executing build is known directly; remote versions never grant authority.
                if (id == self || builds is null) { return true; }
                var build = builds.GetValueOrDefault(id) ?? new(null, MinimumHostVersion, "unknown");
                if (build.Status == "compatible") { return true; }
                var warning = build.Warning(id);
                placement = buildWarning = warning;
                if (reported.Add(warning)) { AgentPipeLaunch.Write(log, "fleet placement: " + warning); }
                return build.Status != "outdated";
            }
            async Task<FleetPlacementCandidate> Observe(string id)
            {
                deadline.Token.ThrowIfCancellationRequested();
                var started = time.GetUtcNow();
                var candidate = id == self ? await ProbeLocalAsync(query, deadline.Token) : (await link.RequestAsync(id, account, Op,
                    JsonSerializer.SerializeToElement(query, ProtocolJson.Options), deadline.Token))
                    .Deserialize<FleetPlacementCandidate>(ProtocolJson.Options) ?? throw new JsonException("missing placement evidence");
                deadline.Token.ThrowIfCancellationRequested();
                // Peer sample age uses one peer clock; include the full round trip on the source clock.
                if (id != self && candidate is { Load: { } load, Eligibility: { } eligibility } && load.ObservedAt <= eligibility.ObservedAt)
                { candidate = candidate with { Load = load with { ObservedAt = started - (eligibility.ObservedAt - load.ObservedAt) },
                    Eligibility = eligibility with { ObservedAt = started } }; }
                return candidate;
            }
            bool Current() => disposal is null && !shutdown.IsCancellationRequested && mode.On && credentials.IsLive(caller) && account == link.Account && self == link.Self
                && SameHosts(roster, link.AuthenticatedPresence);
            var hosts = roster.Presence.Where(p => p.Kind == "host").Select(p => p.Id).Append(self).Distinct(StringComparer.Ordinal).ToArray();
            var candidates = new List<FleetPlacementCandidate>();
            var builds = await ReadBuilds();
            // #7793: every host was observed inside the one try around the whole request, so a single host that was
            // unreachable, had lite mode off, answered with an error or was busy with another probe refused the placement
            // though others could take it. A host that cannot be observed is not a candidate; nothing is sent to it. Its
            // failure is kept and answers the request, as before, only when no other host can be chosen.
            Exception? unobserved = null;
            foreach (var id in hosts)
            {
                if (!Compatible(id, builds)) { continue; }
                try
                {
                    var candidate = await Observe(id);
                    if (candidate.DeviceId != id) { throw new JsonException("placement identity mismatch"); }
                    candidates.Add(candidate);
                }
                // The request's own deadline or a stop ends the placement; it is not one host's failure.
                catch (Exception e) when (!deadline.IsCancellationRequested && e is IOException or UnauthorizedAccessException or JsonException
                    or InvalidOperationException or ArgumentException or TimeoutException or OperationCanceledException or LitePeerOfflineException
                    or LitePeerNotTrustedException or System.Net.WebSockets.WebSocketException or KeyNotFoundException)
                {
                    unobserved ??= e;
                    AgentPipeLaunch.Write(log, $"fleet placement: {(id == self ? "this host" : "a peer")} could not be observed ({e.GetType().Name}); not a candidate");
                }
            }
            var choice = FleetPlacement.Recommend(candidates, Current(), Limits, time.GetUtcNow());
            placement = buildWarning ?? choice.Reason;
            target = choice.DeviceId;
            if (target is null && unobserved is not null) { System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(unobserved); }
            if (target is null) { requests.Refuse(key, "target-offline"); return Refuse("target-offline"); }
            if (!Compatible(target, await ReadBuilds()))
            { placement = buildWarning; return Refuse("policy"); }
            placement = buildWarning ?? choice.Reason;
            var fresh = await Observe(target);
            if (!Compatible(target, await ReadBuilds())) { return Refuse("policy"); }
            if (!SameHosts(roster, link.AuthenticatedPresence)) { return Refuse("target-offline"); }
            if (!Current() || fresh.DeviceId != target
                || FleetPlacement.Recommend([fresh], true, Limits, time.GetUtcNow()).DeviceId != target)
            { requests.Refuse(key, "policy"); return Refuse("policy"); }
            if (!audit.Append(new("local", input.Request.ToString("D"), credentials.PrincipalOf(caller), caller.Chain,
                Op, target, "selected", placement)))
            {
                // Owner (Dec 14): an ungranted (Phase 1) launch is never refused for the host's own bookkeeping; the placement fence still holds.
                if (!FleetGrantLaunch.Ungranted(input)) { return Refuse("audit-unavailable"); }
                log?.Invoke($"fleet placement {input.Request.ToString("N")[..8]}: selected row not written; sending without it");
            }
            if (!requests.Begin(key)) { return Refuse("audit-unavailable"); }
            sent = true;
            var receipt = await dispatch(caller, input with { Target = target });
            if (receipt.Registered && receipt.Result is { Outcome: LaunchOutcome.Started, Session: { } session })
            { requests.Launched(key, session); }
            else { requests.Fail(key, receipt.Reason ?? "unconfirmed"); }
            return receipt with { Target = target, PlacementReason = placement };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException
            or ArgumentException or TimeoutException or OperationCanceledException or LitePeerOfflineException or LitePeerNotTrustedException
            or System.Net.WebSockets.WebSocketException or KeyNotFoundException)
        {
            // Once dispatch begins, even a ledger-write failure is uncertain, never another placement.
            if (sent) { return FleetGrantLaunch.Receipt(null, new(LaunchOutcome.Unconfirmed), input,
                e is IOException or UnauthorizedAccessException ? "audit-unavailable" : "unavailable")
                with { Target = target, PlacementReason = placement }; }
            return Refuse(e is FleetLaunchDenied denied ? (FleetLaunchCommands.Reasons.Contains(denied.Message, StringComparer.Ordinal) ? denied.Message : "policy") : e is LitePeerOfflineException ? "target-offline"
                : e is LitePeerNotTrustedException ? "peer-not-trusted"
                : e is IOException or UnauthorizedAccessException ? "audit-unavailable" : "unavailable");
        }
        finally
        {
            try { if (reserved && requests!.Get(key) is { Finished: false }) { requests.Fail(key, "unconfirmed"); } }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { AgentPipeLaunch.Write(log, "fleet placement fence could not be settled; retained until restart"); }
        }
    }
}
