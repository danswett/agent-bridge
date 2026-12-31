using System.Text.Json.Serialization;
using AgentBridge.Host.Fleet.Grants;

namespace AgentBridge.Host;

public sealed record GateAuditMetadata(int V, Guid Operation, Guid Run, long Sequence, string Phase, string Path,
    string ActorKind, Guid Incarnation, string ReasonCode, Guid? Question = null, string? LaunchBinding = null, string? GrantBinding = null,
    ProcessInstance? LaunchProcess = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientKind = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientPlatform = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Generation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayloadDigest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GrantCaps? Caps = null,
    // CLIENT-REPORTED, evidence only (owner decision on #4044): the session id the answering card showed. Written as received once it has this plain
    // shape, on person-client answer rows; read by no gate, grant, policy or projection (pinned by ClientReportedCardTargetPinTests).
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ClientReportedCardTarget = null,
    // The coordinator role a PERSON's launch gave the session (#4318 slice 3), on that launch's rows only; also in the launch record, which is what
    // fleet.resume reads. Omitted when absent, so a row written without it keeps its exact bytes and chain hash.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CoordinatorRole = null,
    // The agent launch scope a person's launch gave the session (the May start agents tick, #2777), on that launch's rows only; omitted when absent.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AgentScope = null)
{
    internal static bool CardTargetShape(string value) => value.Length is >= 1 and <= Protocol.Limits.CardTarget && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
    // The client the host's verified roster says the principal device is (ha-audit-client-field.md): both or neither, from closed sets,
    // only on a relay person-client answer or stop. Omitted when absent, so a row written without it keeps its exact bytes and chain hash.
    static readonly HashSet<string> ClientKinds = new(["app", "pwa", "phone"], StringComparer.Ordinal);
    static readonly HashSet<string> ClientPlatforms = new(["windows", "macos", "linux", "ios", "ipados", "android"], StringComparer.Ordinal);
    bool ClientValid(string action) => ClientKind is null && ClientPlatform is null || ActorKind == "person-client" && Path == "relay" && Phase != "control"
        && action is "session.answer" or "session.stop" && ClientKind is { } kind && ClientKinds.Contains(kind) && ClientPlatform is { } platform && ClientPlatforms.Contains(platform);
    internal bool Valid(string action, string? target, string outcome) =>
        V == 1 && Operation != Guid.Empty && (Run != Guid.Empty || action is ("session.launch" or "session.answer" or "session.stop" or "grant.issue" or "grant.revoke" or "grant.reserve" or "grant.update") && Phase != "control") && Sequence > 0
        && Phase is "intent" or "terminal" or "control" && Path is "relay" or "local" or "legacy-ha"
        && ActorKind is "person-client" or "agent" or "ha-component"
        && (LaunchBinding is null || action == "session.launch" && LaunchBinding.Length == 64 && LaunchBinding.All(char.IsAsciiHexDigit))
        && (LaunchProcess is null || action == "session.launch" && Phase == "terminal" && outcome == "started"
            && target is { } session && GrantValidator.Target(new(session, LaunchProcess)))
        && (GrantBinding is null ? action is not ("grant.issue" or "grant.revoke" or "grant.reserve" or "grant.update")
            : action is ("grant.issue" or "grant.revoke" or "grant.reserve" or "grant.update") && GrantBinding.Length == 64 && GrantBinding.All(char.IsAsciiHexDigit))
        && ClientValid(action)
        // Stop rows may also record the grant generation, the request payload digest and the caps in force, all
        // three or none. Rows written before they existed carry none and stay valid; a reader that does not know
        // the fields ignores them (the line hash covers the raw line, not the parsed row).
        && (Generation is null && PayloadDigest is null && Caps is null
            || action == "session.stop" && Phase is "intent" or "terminal" && Generation is > 0
            && PayloadDigest is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit) && GrantValidator.Positive(Caps))
        && (AgentScope is null || action == "session.launch" && ActorKind == "person-client" && Phase != "control" && AgentScope == Protocol.AgentProtocol.ScopeReadReplyLaunch)
        && (CoordinatorRole is null || action == "session.launch" && ActorKind == "person-client" && Phase != "control" && Protocol.LaunchProtocol.IsRole(CoordinatorRole))
        && (ClientReportedCardTarget is null || action == "session.answer" && ActorKind == "person-client" && Phase != "control" && CardTargetShape(ClientReportedCardTarget))
        && ReasonCode is "none" or "refused" or "failed" or "unconfirmed" or "busy" or "cancelled" or "forced"
        && (Phase == "control" ? target == "profile" && (action is "gate.start" or "gate.pause" or "gate.reset" or "gate.seal")
            && (outcome is "prepared" or "paused" or "reset" or "sealed" or "invalidated")
            : Incarnation != Guid.Empty && Guid.TryParse(target, out var id) && id != Guid.Empty && target == id.ToString()
            && GateAuditProjection.SuccessFor(action) is { } success
            && (outcome == success || outcome is "attempted" or "reserved" or "refused" or "failed" or "unconfirmed" || action == "session.stop" && outcome is "confirm" or "busy")
            && (action == "session.answer" ? Question is { } question && question != Guid.Empty : Question is null));
}

internal sealed record ClientIdentity(string Kind, string Platform);

internal sealed record GateAuditTotal(string Action, string Path, string ActorKind, int Successes);
internal sealed record GateAuditReport(IReadOnlyList<GateAuditTotal> Totals, IReadOnlyList<string> IncompleteReasons, bool Invalidated,
    int LegacyHaDispatches = 0, int UnauditedWrites = 0);

internal static class GateAuditProjection
{
    internal static string? SuccessFor(string action) => action switch
    {
        "session.launch" => "started", "session.answer" => "delivered", "session.stop" => "ended",
        "grant.issue" => "issued", "grant.revoke" => "revoked",
        "grant.reserve" => "admitted", "grant.update" => "updated", _ => null
    };

    internal static (List<AuditCommands.Row> Rows, bool Complete) Load(string profile, Action<string>? fault = null, bool alreadyLocked = false, Action<long, bool>? boundary = null, AuditLockTiming? lockTiming = null,
        Action<long, DateTimeOffset?>? acknowledged = null)
    {
        profile = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(profile));
        var rows = new List<AuditCommands.Row>();
        var error = new StringWriter();
        var code = AuditCommands.Read(["audit", "--profile", System.IO.Path.GetFileName(profile)],
            System.IO.Path.GetDirectoryName(profile)!, TextWriter.Null, error, rows.Add, fault, alreadyLocked, boundary, lockTiming, acknowledged: acknowledged);
        return (rows, code == 0 && error.GetStringBuilder().Length == 0);
    }

    internal static GateAuditReport Read(string profile, Guid run)
    {
        var coverage = false;
        var adopted = false;
        long retained = 0;
        (long Through, DateTimeOffset? At) acknowledged = (0, null);
        var (rows, complete) = Load(profile, fault => coverage |= fault == "coverage-break",
            boundary: (floor, unproven) => { retained = floor; adopted = unproven; }, acknowledged: (through, at) => acknowledged = (through, at));
        return Project(rows, complete && !adopted, run, coverage: coverage || retained > 0, retainedThrough: retained,
            acknowledgedThrough: acknowledged.Through);
    }

    // The retirement counters over a time window (owner decision, Nov 22): every operation whose first row is at or
    // after `since`, whatever its run. A restart is a new start date. Evidence trimmed by retention makes the answer
    // INCOMPLETE only when a stream's retained gate rows begin after the window start (TrimmedIntoWindow), because only then
    // could rows in the window have been lost.
    // Whether trimming could have removed evidence inside the window. Launches live in launches-*.jsonl and every other
    // action in agents-*.jsonl, each with its own head and retained floor, so each stream is judged only from its own gate
    // rows: a stream trimmed to a floor above zero whose oldest retained gate row begins after the window start (or that
    // has none) may have lost rows from the window. An old row in the other stream proves nothing about this one.
    internal static bool TrimmedIntoWindow(IReadOnlyList<AuditCommands.Row> rows, long agentsRetained, long launchesRetained, DateTimeOffset since)
    {
        static bool Stream(IEnumerable<AuditCommands.Row> gateRows, long retained, DateTimeOffset since) =>
            retained > 0 && (!gateRows.Any() || gateRows.Min(r => r.At) > since);
        var gate = rows.Where(r => r.Gate is not null).ToArray();
        return Stream(gate.Where(r => r.Action != "session.launch"), agentsRetained, since)
            || Stream(gate.Where(r => r.Action == "session.launch"), launchesRetained, since);
    }
    internal static GateAuditReport ReadWindow(string profile, DateTimeOffset since)
    {
        var coverage = false;
        var adopted = false;
        long retained = 0;
        (long Through, DateTimeOffset? At) acknowledged = (0, null);
        var (rows, complete) = Load(profile, fault => coverage |= fault == "coverage-break",
            boundary: (floor, unproven) => { retained = floor; adopted = unproven; }, acknowledged: (through, at) => acknowledged = (through, at));
        // No audit folder, or no durable heads yet, means nothing was trimmed: read the launches head only when it exists.
        var auditFolder = Path.Combine(profile, AgentAuditLog.FolderName);
        var launchesRetained = Directory.Exists(auditFolder) && AgentAuditLog.HasHeads(auditFolder) ? AgentAuditLog.RetainedThrough(auditFolder, launch: true) : 0;
        var trimmedIntoWindow = TrimmedIntoWindow(rows, retained, launchesRetained, since);
        var report = Project(rows, complete && !adopted, Guid.Empty, coverage: coverage, retainedThrough: retained, since: since,
            acknowledgedThrough: acknowledged.Through, acknowledgedAt: acknowledged.At);
        // Trimmed evidence is missing evidence, not a proven break: INCOMPLETE. A coverage-break fault the heads report stays a FAIL.
        return trimmedIntoWindow ? report with { IncompleteReasons = [.. report.IncompleteReasons, "retention-trimmed-into-window"] } : report;
    }

    internal static GateAuditReport Project(IReadOnlyList<AuditCommands.Row> rows, bool complete, Guid run, Guid? onlyOperation = null, bool coverage = false, long retainedThrough = 0,
        DateTimeOffset? since = null, long acknowledgedThrough = 0, DateTimeOffset? acknowledgedAt = null)
    {
        var reasons = new HashSet<string>();
        if (run == Guid.Empty && since is null) { reasons.Add("missing-run-context"); }
        if (!complete) { reasons.Add("audit-incomplete"); }
        if (coverage) { reasons.Add("coverage-break"); }
        // #7041 A3: sequences the person acknowledged as a gap are not a break, but a run or window that crossed it is not whole.
        var floor = Math.Max(retainedThrough, acknowledgedThrough);
        if (since is not null ? acknowledgedAt >= since : acknowledgedThrough > 0 && rows.Any(r => r.Gate is { } g && g.Run == run && g.Sequence <= acknowledgedThrough))
        { reasons.Add("acknowledged-gap"); }
        var sequences = rows.Where(r => r.Gate is not null).Select(r => r.Gate!.Sequence).Order().ToArray();
        if (sequences.Distinct().Count() != sequences.Length
            || sequences.Where(s => s > floor).Where((s, i) => s != floor + i + 1L).Any()) { reasons.Add("sequence-break"); }
        // The window counts launches, approvals and stops only: grant.* rows are not credit, and repeat reserves share an identity.
        var pool = rows.Where(r => r.Gate is { } g && g.Phase != "control" && (since is not null ? !r.Action.StartsWith("grant.", StringComparison.Ordinal) : g.Run == run)
            && (onlyOperation is null || g.Operation == onlyOperation));
        if (since is { } start) { pool = pool.GroupBy(r => r.Gate!.Operation).Where(o => o.Min(r => r.At) >= start).SelectMany(o => o); }
        var selected = pool.OrderBy(r => r.Gate!.Sequence).ToArray();
        if (selected.Length == 0) { reasons.Add(since is null ? "missing-run-evidence" : "missing-window-evidence"); }
        var totals = new Dictionary<(string Action, string Path, string ActorKind), int>();
        var identities = new HashSet<(string Action, string? Target, Guid Incarnation, Guid? Question)>();
        var invalidated = coverage;
        var haDispatches = 0;
        foreach (var operation in selected.GroupBy(r => r.Gate!.Operation))
        {
            var first = operation.First();
            var gate = first.Gate!;
            var launch = first.Action == "session.launch";
            var binding = launch && first.Target == first.Request;
            var key = (first.Action, gate.Path, gate.ActorKind);
            totals.TryAdd(key, 0);
            var terminals = operation.Where(r => r.Gate!.Phase == "terminal").ToArray();
            if (launch && !Guid.TryParseExact(first.Request, "D", out _)
                || operation.Any(r => r.Action != first.Action || launch && r.Request != first.Request
                || r.Target != first.Target && (!binding || r.Gate?.Phase != "terminal") || r.Gate is not { } other || other.Path != gate.Path
                || other.ActorKind != gate.ActorKind || other.Incarnation != gate.Incarnation || other.Question != gate.Question
                || other.LaunchBinding != gate.LaunchBinding)
                || since is null && rows.Any(r => r.Gate is { } other && other.Operation == gate.Operation && other.Run != run)
                || terminals.Select(r => (r.Outcome, r.Gate!.ReasonCode, r.Target, r.Gate.LaunchProcess)).Distinct().Count() > 1)
            { invalidated = true; continue; }
            if (gate.Phase == "terminal" && operation.All(r => r.Gate is { Phase: "terminal" }
                && (first.Action == "session.answer" && r.Gate.ReasonCode == "refused" && r.Outcome == "refused"
                    || first.Action == "session.stop" && r.Outcome is "refused" or "busy" or "failed"))) { continue; }
            // Any operation that reached dispatch through the HA connector is a fallback, whether or not it succeeded.
            if (gate.Path == "legacy-ha") { haDispatches++; }
            if (gate.Phase != "intent" || terminals.Length == 0 || terminals[0].Outcome is "attempted" or "reserved" or "unconfirmed")
            { reasons.Add("unresolved-intent"); continue; }
            if (terminals[0].Outcome == SuccessFor(first.Action) && (run != Guid.Empty || since is not null))
            {
                if (!identities.Add((first.Action, terminals[0].Target, launch ? Guid.Empty : gate.Incarnation, gate.Question))) { invalidated = true; continue; }
                totals[key]++;
            }
        }
        // Each person's audit_write_failed row counts actions performed with no audit row: a FAIL. An old HA one is display only.
        var unaudited = 0;
        if (since is { } window)
        {
            unaudited = rows.Where(r => r.Action == "audit_write_failed" && r.Principal == "person:client" && r.At >= window)
                .Sum(r => int.TryParse(r.Target, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 1);
        }
        return new(totals.Select(p => new GateAuditTotal(p.Key.Action, p.Key.Path, p.Key.ActorKind, p.Value)).ToArray(),
            reasons.Order(StringComparer.Ordinal).ToArray(), invalidated, haDispatches, unaudited);
    }
}
