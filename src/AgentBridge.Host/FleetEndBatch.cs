using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record FleetEndBatchRequest(Guid Request, Guid Grant, IReadOnlyList<string> Sessions, string? Target = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? ChiefOverride = null);
internal sealed record FleetEndBatchResult(string Session, string Outcome, string? Reason = null);
internal sealed record FleetEndBatchReceipt(Guid Request, IReadOnlyList<FleetEndBatchResult> Results, string? Reason = null);
internal sealed record FleetEndBatchInput(int Version, Guid Request, Guid Grant, IReadOnlyList<string> Sessions, string? Target = null, bool? ChiefOverride = null);
internal sealed record FleetEndBatchReply(Guid Request, IReadOnlyList<AgentBridge.Protocol.FleetEndBatchResult> Results, string? Reason = null);

internal sealed class FleetEndBatch(string folder, AgentAuditLog audit,
    Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>> stop, Func<AgentCredential, Guid, (string? Denied, long Generation, bool Chief)> standing,
    Func<AgentCredential, string> principal)
{
    internal const string Op = "fleet.end.batch";
    internal Action<string, Task>? LeaseAttempted { get; init; }
    internal async Task<FleetEndBatchReceipt> HandleAsync(AgentCredential caller, FleetEndBatchRequest request,
        Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>>? execute = null)
    {
        var input = request with { Sessions = request.Sessions.ToArray() };
        FleetEndBatchReceipt Refused(string reason) { audit.Say($"fleet end batch refused: {reason}"); return new(input.Request, [], reason); }
        // A canonical ID and its 16-hex alias resolve to one target, so they count once.
        if (input.Request == Guid.Empty || input.Sessions.Count is < 1 or > 200
            || input.Sessions.Any(s => !(FleetSessionId.IsCanonical(s) || input.Grant != Guid.Empty && s is { Length: 16 }
                && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')))
            || input.Sessions.DistinctBy(s => s.Replace("-", "")[..16], StringComparer.Ordinal).Count() != input.Sessions.Count)
        { return Refused("bad-argument"); }
        AgentAuditEntry Entry(string target, string outcome, string reason) =>
            new("local", input.Request.ToString(), principal(caller), caller.Chain, Op, target, outcome, reason);
        FleetEndBatchResult Missing(string session) => new(session, "unproved", "unrecorded-result");
        try
        {
            var (denied, generation, chief) = standing(caller, input.Grant);
            if (denied is not null) { return Refused(denied); }
            var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
            { input, caller.Id, caller.Session, caller.RootPid, caller.RootStartUtc, generation })));
            using (await FleetEndGates.EnterAsync(folder, "end-batch-binding"))
            using (AgentAuditLog.Lock(Path.Combine(folder, "fleet-end-batch")))
            {
                var (rows, complete) = GateAuditProjection.Load(folder, lockTiming: audit.LockTiming);
                if (!complete) { return Refused("audit-unavailable"); }
                var recorded = rows.Where(r => r.Action == Op && r.Request == input.Request.ToString()).ToArray();
                if (recorded.Length > 0)
                {
                    var intents = recorded.Where(r => r.Outcome == "reserved").ToArray();
                    if (intents.Length != 1 || intents[0].Reason != digest || recorded.Any(r => r.Principal != principal(caller)))
                    { return Refused("duplicate-id"); }
                    var terminals = recorded.Where(r => r.Outcome != "reserved").ToArray();
                    if (terminals.Any(r => !input.Sessions.Contains(r.Target, StringComparer.Ordinal) || !Valid(r.Outcome, r.Reason))
                        || terminals.Select(r => r.Target).Distinct(StringComparer.Ordinal).Count() != terminals.Length)
                    { return Refused("audit-unavailable"); }
                    return new(input.Request, input.Sessions.Select(s => terminals.FirstOrDefault(r => r.Target == s) is { } row
                        ? new FleetEndBatchResult(s, row.Outcome, row.Reason is { Length: > 0 } reason ? reason : null) : Missing(s)).ToArray());
                }
                if (rows.Count(r => r.Action == Op && r.Outcome == "reserved") >= 4096) { return Refused("journal-full"); }
                // Bind every target before any stop; missing results on replay are uncertainty, never permission to dispatch again.
                if (!audit.Append(Entry(input.Request.ToString(), "reserved", digest))) { return Refused("audit-unavailable"); }
            }
            using var recording = new CancellationTokenSource();
            var results = await Task.WhenAll(input.Sessions.Select(session => Task.Run(() => EndAsync(session))));
            return new(input.Request, results);

            async Task<FleetEndBatchResult> EndAsync(string session)
            {
                try { return await DispatchAsync(session); }
                catch (OperationCanceledException) when (recording.IsCancellationRequested) { return Missing(session); }
            }
            async Task<FleetEndBatchResult> DispatchAsync(string session)
            {
                var child = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{Op}/1|{input.Request}|{session}"))[..16]);
                // Conflicting waiters must not occupy execution slots needed by independent targets.
                using var requestLease = await FleetEndGates.RequestAsync(folder, child, recording.Token);
                var sessionWait = FleetEndGates.SessionAsync(folder, session, recording.Token);
                LeaseAttempted?.Invoke("session", sessionWait);
                using var sessionLease = await sessionWait;
                var dispatch = FleetEndGates.EnterAsync(folder, "end-batch-dispatch", permits: 8, recording.Token);
                LeaseAttempted?.Invoke("dispatch", dispatch);
                using var slot = await dispatch;
                if (recording.IsCancellationRequested) { return Missing(session); }
                FleetStopReceipt receipt;
                try { receipt = await (execute ?? stop)(caller, new(1, child, input.Grant, session, input.Target, input.ChiefOverride == true || chief ? true : null)); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    audit.Say("fleet end batch session outcome unproved: single-end failure");
                    receipt = new(child, input.Grant, 0, "unconfirmed", "single-end-failure");
                }
                var result = receipt.Request != child || receipt.Grant != input.Grant
                    ? new(session, "unproved", "invalid-receipt")
                    : receipt.Outcome switch
                    {
                        "ended" when receipt.Reason is null => new FleetEndBatchResult(session, "ended", null),
                        "refused" when receipt.Reason is { Length: > 0 and <= 200 } => new(session, "refused", receipt.Reason),
                        "unconfirmed" when receipt.Reason is { Length: > 0 and <= 200 } => new(session, "unproved", receipt.Reason),
                        _ => new(session, "unproved", "invalid-receipt")
                    };
                using (await FleetEndGates.EnterAsync(folder, "end-batch-binding"))
                {
                    try
                    {
                        using var bindingLock = AgentAuditLog.Lock(Path.Combine(folder, "fleet-end-batch"));
                        if (!audit.Append(Entry(session, result.Outcome, result.Reason ?? ""), retryableLock: false, onFailure: recording.Cancel))
                        { recording.Cancel(); return Missing(session); }
                        return result;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { recording.Cancel(); }
                }
                audit.Say("fleet end batch session outcome unproved: result commit unavailable");
                return Missing(session);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return Refused("audit-unavailable"); }
    }
    static bool Valid(string outcome, string? reason) => outcome is "ended" or "already-ended" ? string.IsNullOrEmpty(reason)
        : outcome is "refused" or "unproved" && reason is { Length: > 0 and <= 200 };
}

public sealed partial class FleetStopCommands
{
    FleetEndBatch? batch;
    internal async Task<FleetEndBatchReply> HandleBatchRequestAsync(AgentCredential caller, JsonElement data)
    {
        FleetEndBatchInput? input = null;
        AgentBridge.Protocol.FleetEndBatchRequest targets;
        try
        {
            if (data.ValueKind != JsonValueKind.Object || ProtocolJson.ByteCount(data) > 16384
                || data.EnumerateObject().GroupBy(p => p.Name).Any(g => g.Count() != 1)
                || data.EnumerateObject().Any(p => p.Name is not ("version" or "request" or "grant" or "sessions" or "target" or "chiefOverride"))
                || !data.TryGetProperty("version", out var version) || version.ValueKind != JsonValueKind.Number)
            { throw new JsonException("invalid batch envelope"); }
            input = data.Deserialize<FleetEndBatchInput>(Json);
            if (input is null || input.Version != 1 || input.Request == Guid.Empty)
            { throw new JsonException("invalid batch identity"); }
            targets = AgentBridge.Protocol.FleetEndBatchRequest.Create(input.Sessions);
        }
        catch (JsonException)
        {
            audit.Say("fleet end batch refused: bad-argument");
            return new(input?.Request ?? Guid.Empty, [], "bad-argument");
        }
        var result = await HandleBatchAsync(caller, new(input.Request, input.Grant, targets.Sessions, input.Target, input.ChiefOverride));
        return new(result.Request, result.Results.Select(row =>
        {
            if (row.Outcome == "refused" && !FleetEndCommands.Reasons.Contains(row.Reason, StringComparer.Ordinal))
            {
                audit.Say("fleet end batch result unproved: invalid single-end refusal code");
                return AgentBridge.Protocol.FleetEndBatchResult.Create(row.Session, "unproved");
            }
            // Diagnostic reasons stay in the durable audit; the wire contract gives only refusals a reason.
            return AgentBridge.Protocol.FleetEndBatchResult.Create(row.Session, row.Outcome,
                row.Outcome == "refused" ? row.Reason : null);
        }).ToArray(), result.Reason);
    }

    internal Task<FleetEndBatchReceipt> HandleBatchAsync(AgentCredential caller, FleetEndBatchRequest input,
        Func<string, string, Task<FleetEndCommands.TargetRead>>? readTarget = null) =>
        (batch ??= new(folder, audit, (agent, item) => HandleCoreAsync(
            new(credentials.PrincipalOf(agent), agent.Chain, "local", agent, null),
            JsonSerializer.SerializeToElement(item, ProtocolJson.Options), ownsLeases: true),
            Standing, credentials.PrincipalOf)).HandleAsync(caller, input, readTarget is null ? null
                : (agent, item) => HandleCoreAsync(new(credentials.PrincipalOf(agent), agent.Chain, "local", agent, null),
                    JsonSerializer.SerializeToElement(item, ProtocolJson.Options), readTarget, ownsLeases: true));
    (string?, long, bool) Standing(AgentCredential caller, Guid grant)
    {
        GrantSubject subject;
        // #10503: the Chief ends by record at any scope, in a batch as one by one; each item is still checked as a single end.
        var chief = grant == Guid.Empty && Chief(caller);
        try { subject = FleetGrantLaunch.Subject(credentials, account() ?? "", device, caller, grant == Guid.Empty && (chief || HostSettings.RestrictionsOff(folder))); }
        catch (FleetLaunchDenied) { return ("caller", 0, false); }
        // #10262 (after #10240): by record, only read+reply+launch (or the Chief) may end; refuse before any reservation.
        if (grant == Guid.Empty && caller.Scope != AgentProtocol.ScopeReadReplyLaunch && !chief) { return ("policy", 0, false); }
        var (denied, generation) = ((string?)null, 0L);
        var result = grant == Guid.Empty ? new GrantStoreResult(GrantStoreProblem.None) : store.Transaction(state =>
        {
            var found = store.Find(state, grant, state.Grants.SingleOrDefault(g => g.Id == grant)?.Generation ?? 1, checkTime: true);
            denied = !found.Usable ? FleetGrantLaunch.StoreReason(found.Problem)
                : state.Counters is { } seen && seen.ObservedAt > DateTimeOffset.UtcNow ? "grant-expired"
                : !found.Grant!.Subjects.Contains(subject) ? "scope" : null;
            generation = found.Grant?.Generation ?? 0;
            return (null, new(GrantStoreProblem.None));
        }, allowNew: false);
        if (!result.Usable || denied is not null) { return (denied ?? FleetGrantLaunch.StoreReason(result.Problem), 0, false); }
        var (settings, problem) = HostSettings.Load(folder);
        return (problem is not null || settings.SectionProblems.Any() ? "policy" : settings.ReadOnly || sessions.ReadOnly?.Invoke() is not null
            || !settings.Agents.Enabled || !settings.Launch.Enabled ? "kill-switch" : null, generation, chief);
    }
}
