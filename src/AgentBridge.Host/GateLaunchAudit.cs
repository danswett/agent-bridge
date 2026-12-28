using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Only the run-control writer assigns this context; ingress never infers it from a request or journal.
internal sealed record GateRunContext(Guid Run);
internal sealed record GateLaunchIngress(string Path, string ActorKind, string Principal, GateRunContext? Run, string? Grant = null);

internal static class GateLaunchAudit
{
    internal static readonly string Ungranted = Guid.Empty.ToString("D");
    internal static async Task<LaunchResult> LaunchAsync(ISessionLauncher launcher, LaunchRequest request, string peer,
        AgentAuditLog audit, GateLaunchIngress ingress, CancellationToken ct = default, bool fleet = false, Func<string?>? refusal = null,
        Action<string>? confirmed = null, Func<string, StopTarget?>? registeredTarget = null, Func<string?>? dispatch = null,
        string[]? chain = null, bool recoverOnly = false)
    {
        if (!Guid.TryParseExact(request.Request, "D", out var id)) { return Refused("request must be a UUID"); }
        // #9431: recovery only reads an existing audited launch back; without one it says unknown and never launches.
        LaunchResult Unknown() => new(LaunchOutcome.Unconfirmed, "whether this request started is not known");
        Task<LaunchResult> Unaudited() => dispatch is null ? launcher.LaunchAsync(request, peer, ct) : launcher.LaunchAsync(request, peer, dispatch, ct);
        // Owner (Dec 14): an ungranted (Phase 1) agent launch is never refused for the host's own bookkeeping. Its own launch request record
        // already fences a repeat of the id, so an audit that cannot be read or written is logged and the launch goes ahead through the same
        // audited launcher call (start-turn recheck and worker record kept). A grant's launch still needs its evidence.
        var phase1 = ingress.Grant == Ungranted && !fleet;
        void Unrecorded(string stage) => audit.Say($"agent launch unaudited: stage={stage} request={id:D}; launched without its audit row");
        AuditCommands.Row[] matching = [];
        AuditCommands.Row? first = null;
        // Owner decision (b): an HA launch is still started when its audit cannot be written or read; the failure is recorded and counted.
        if (!audit.Bootstrap())
        {
            if (recoverOnly) { return Unknown(); }
            if (phase1) { Unrecorded("bootstrap"); }
            else if (ingress.Path != "legacy-ha") { return Refused("the launch audit could not establish its existing evidence"); }
            else { audit.RecordUnauditedHa("launch", id.ToString()); return await Unaudited(); }
        }
        else
        {
            long retained = 0;
            var (rows, complete) = GateAuditProjection.Load(audit.Profile, boundary: (floor, _) => retained = floor);
            matching = rows.Where(r => r.Action == "session.launch" && r.Request == id.ToString()).ToArray();
            first = matching.FirstOrDefault();
            var report = GateAuditProjection.Project(rows, complete, first?.Gate?.Run ?? ingress.Run?.Run ?? Guid.Empty, first?.Gate?.Operation,
                retainedThrough: retained);
            if (!complete || (first is not null && report.Invalidated) || report.IncompleteReasons.Contains("sequence-break")
                || !audit.Verify().Intact || !audit.Verify(launch: true).Intact)
            {
                if (recoverOnly) { return Unknown(); }
                if (ingress.Path == "legacy-ha" && first is null) { audit.RecordUnauditedHa("launch", id.ToString()); return await Unaudited(); }
                // A row already naming this id can't be told from a launch that started, so that one still refuses.
                if (!phase1 || first is not null) { return Refused("the launch audit is incomplete; check for an existing launch at the machine"); }
                Unrecorded("incomplete");
            }
        }
        if (recoverOnly && first is null) { return Unknown(); }
        var binding = LaunchService.RequestBinding(request);
        if (first is not null)
        {
            if (first.Gate is not { Phase: "intent" } gate || first.Target != id.ToString() || gate.Incarnation != gate.Operation
                || first.Principal != ingress.Principal || gate.LaunchBinding != binding
                || ingress.Grant is not null && first.Grant != ingress.Grant
                || gate.Path != ingress.Path || gate.ActorKind != ingress.ActorKind
                || matching.Any(r => r.Principal != first.Principal || r.Gate is not { } other
                    || other.Operation != gate.Operation || other.LaunchBinding != binding))
            { return Refused("the request conflicts with its durable launch binding"); }
            var terminal = matching.FirstOrDefault(r => r.Gate?.Phase == "terminal" && r.Outcome == "started");
            // #8257 review: reconciled as the original audited call (worker mode, live checks), so an ungranted worker is not refused.
            // #10373 review: never in recovery (recoverOnly), which only reads a start back: reconciling can spawn a suspended resume's keeper.
            Task<LaunchResult>? Reconcile() => terminal is null && !recoverOnly ? launcher.ReconcileHeadlessAsync(request, peer, worker: phase1,
                dispatch: ingress.Grant is not null ? () => refusal?.Invoke() : dispatch) : null;
            Task<LaunchResult>? reconciling;
            if (launcher.ReplayAuditedAsync(request, peer) is { } remembered)
            {
                var result = await remembered;
                // #7524: an ungranted (Phase 1) launch that started says started; only a grant needs the terminal row to report it.
                if (ingress.Grant is not null && ingress.Grant != Ungranted && terminal is null && result.Outcome == LaunchOutcome.Started)
                { return new(LaunchOutcome.Unconfirmed, "audit-unavailable"); }
                if (terminal is null || result.Outcome == LaunchOutcome.Started && result.Session == terminal.Target)
                {
                    // #8257 review: a remembered Unconfirmed (or other unstarted answer) is read again from the launch row, so a retry
                    // after the keeper confirms its load sees it rather than the cached answer.
                    if (result.Outcome == LaunchOutcome.Started || (reconciling = Reconcile()) is null) { return result; }
                }
                else { reconciling = null; }
            }
            // #8257 review: a headless resume whose intent a host restart left without its result is reconciled with the launch its request
            // already holds (no second intent), and a start it proves gets the terminal row the restart lost.
            else { reconciling = Reconcile(); }
            if (reconciling is not null)
            {
                var result = await reconciling;
                if (result.Outcome != LaunchOutcome.Started || result.Session is not { } session) { return result; }
                // #8257 review: the row names a process only when this request's own record bound it to that session.
                var process = registeredTarget?.Invoke(session) is { } target && target.Session == session
                    && launcher.BoundTo(id, session, new(target.ProcessInstance.Pid, target.ProcessInstance.StartedAt)) ? target.ProcessInstance : null;
                var written = audit.Append(new AgentAuditEntry(first.Direction ?? "local", id.ToString(), first.Principal, first.Chain ?? [],
                    "session.launch", session, "started", Gate: gate with { Phase = "terminal", LaunchProcess = process }) { Grant = first.Grant });
                if (written) { confirmed?.Invoke(session); }
                return ingress.Grant is not null && ingress.Grant != Ungranted && !written ? new(LaunchOutcome.Unconfirmed, "audit-unavailable") : result;
            }
            return terminal is null
                ? new(LaunchOutcome.Unconfirmed, "the launch was already admitted; its registration is not proven")
                : new(LaunchOutcome.Started) { Session = terminal.Target };
        }

        string? denied = null;
        bool? terminalWritten = null;
        Action<string>? Prepare(Guid operation)
        {
            if ((denied = refusal?.Invoke()) is not null) { return null; }
            var gate = new GateAuditMetadata(1, operation, ingress.Run?.Run ?? Guid.Empty, 0, "intent",
                ingress.Path, ingress.ActorKind, operation, "none", LaunchBinding: binding, CoordinatorRole: request.CoordinatorRole, AgentScope: request.AgentScope);
            var intent = new AgentAuditEntry(ingress.Path == "relay" ? "in" : "local", id.ToString(),
                ingress.Principal, chain ?? [], "session.launch", id.ToString(), "reserved", Gate: gate) { Grant = ingress.Grant ?? (fleet ? "fleet" : null) };
            if (!audit.Append(intent))
            {
                if (phase1) { Unrecorded("intent"); return _ => { }; }
                if (ingress.Path != "legacy-ha") { return null; }
                audit.RecordUnauditedHa("launch", id.ToString());
                return _ => { };
            }
            return session =>
            {
                var process = registeredTarget?.Invoke(session) is { } target && target.Session == session
                    && launcher.FirstRegisteredLaunch(id, session, new(target.ProcessInstance.Pid, target.ProcessInstance.StartedAt))
                    ? target.ProcessInstance : null;
                terminalWritten = audit.Append(intent with { Target = session, Outcome = "started",
                    Gate = gate with { Phase = "terminal", LaunchProcess = process } });
                if (terminalWritten == true) { confirmed?.Invoke(session); }
            };
        }
        var outcome = fleet ? await launcher.LaunchFleetAsync(request, peer, Prepare, ct)
            // #6382: the all-zero grant is an ungranted launch (agents.restrictions off); its record marks a fleet worker the by-record end covers.
            : ingress.Grant == Ungranted ? await launcher.LaunchWorkerAuditedAsync(request, peer, Prepare, () => refusal?.Invoke(), ct)
            : ingress.Grant is not null ? await launcher.LaunchAuditedAsync(request, peer, Prepare, () => refusal?.Invoke(), ct)
            : dispatch is not null ? await launcher.LaunchAuditedAsync(request, peer, Prepare, dispatch, ct)
            : await launcher.LaunchAuditedAsync(request, peer, Prepare, ct);
        if (ingress.Grant is not null && ingress.Grant != Ungranted && outcome.Outcome == LaunchOutcome.Started && terminalWritten != true)
        { return new(LaunchOutcome.Unconfirmed, "audit-unavailable"); }
        return denied is null ? outcome : Refused(denied);
    }

    internal static StopTarget? Started(string folder, string request, string principal, string grant, string? session) =>
        Started(folder, request, principal, grant, session, out _);

    // `failed` names the check that failed (a fixed word, for the host log) when no proof is returned.
    internal static StopTarget? Started(string folder, string request, string principal, string grant, string? session, out string? failed)
    {
        long retained = 0;
        var adopted = false;
        var (rows, complete) = GateAuditProjection.Load(folder, boundary: (floor, unproven) => { retained = floor; adopted = unproven; });
        var matching = rows.Where(r => r.Action == "session.launch" && r.Request == request).ToArray();
        failed = !complete ? "incomplete" : adopted ? "adopted" : null;
        if (failed is not null) { return null; }
        if (matching.FirstOrDefault() is not { Gate: { Phase: "intent", Path: "local", ActorKind: "agent" } gate } first
            || first.Target != request || gate.Incarnation != gate.Operation || gate.LaunchBinding is null) { failed = "intent"; return null; }
        var report = GateAuditProjection.Project(rows, complete, gate.Run, gate.Operation, retainedThrough: retained);
        var terminal = matching.FirstOrDefault(r => r.Gate?.Phase == "terminal" && r.Outcome == "started" && (session is null || r.Target == session));
        failed = report.Invalidated || report.IncompleteReasons.Contains("sequence-break") ? "invalidated"
            : !matching.All(r => r.Principal == principal && r.Grant == grant && r.Gate?.Operation == gate.Operation
                && r.Gate.LaunchBinding == gate.LaunchBinding) ? "binding"
            : terminal is not { Target: not null } ? "terminal" : terminal.Gate?.LaunchProcess is null ? "process" : null;
        return failed is null ? new(terminal!.Target!, terminal.Gate!.LaunchProcess!) : null;
    }

    static LaunchResult Refused(string reason) => new(LaunchOutcome.Refused, reason);
}
