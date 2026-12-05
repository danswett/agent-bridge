using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record FleetEndBatchRequest(Guid Request, Guid Grant, IReadOnlyList<string> Sessions, string? Target = null);
internal sealed record FleetEndBatchResult(string Session, string Outcome, string? Reason);
internal sealed record FleetEndBatchReceipt(Guid Request, IReadOnlyList<FleetEndBatchResult> Results, string? Reason = null);

internal sealed class FleetEndBatch(string folder, AgentAuditLog audit,
    Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>> stop, Func<AgentCredential, bool> live,
    Func<AgentCredential, string> principal)
{
    internal const string Op = "fleet.end.batch";
    readonly SemaphoreSlim serial = new(1);
    internal async Task<FleetEndBatchReceipt> HandleAsync(AgentCredential caller, FleetEndBatchRequest request)
    {
        var input = request with { Sessions = request.Sessions.ToArray() };
        var actor = principal(caller);
        FleetEndBatchReceipt Refused(string reason)
        {
            audit.Say($"fleet end batch refused: {reason}");
            return new(input.Request, [], reason);
        }
        if (input.Request == Guid.Empty || input.Sessions.Count is < 1 or > 200
            || input.Sessions.Distinct(StringComparer.Ordinal).Count() != input.Sessions.Count
            || input.Sessions.Any(s => !(FleetSessionId.IsCanonical(s) || s is { Length: 16 }
                && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))))
        { return Refused("bad-argument"); }
        if (caller.Kind != "session" || !live(caller)) { return Refused("caller"); }
        var digest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        { input, caller.Id, caller.Session, caller.RootPid, caller.RootStartUtc })));
        AgentAuditEntry Entry(string target, string outcome, string reason) =>
            new("local", input.Request.ToString(), actor, caller.Chain, Op, target, outcome, reason);
        FleetEndBatchResult Missing(string session) => new(session, "unproved", "unrecorded-result");
        await serial.WaitAsync();
        try
        {
            using var bindingLock = AgentAuditLog.Lock(Path.Combine(folder, "fleet-end-batch"));
            var (rows, complete) = GateAuditProjection.Load(folder);
            if (!complete) { return Refused("audit-unavailable"); }
            var recorded = rows.Where(r => r.Action == Op && r.Request == input.Request.ToString()).ToArray();
            if (recorded.Length > 0)
            {
                var intents = recorded.Where(r => r.Outcome == "reserved").ToArray();
                if (intents.Length != 1 || intents[0].Reason != digest || recorded.Any(r => r.Principal != actor))
                { return Refused("duplicate-id"); }
                var terminals = recorded.Where(r => r.Outcome != "reserved").ToArray();
                if (terminals.Any(r => !input.Sessions.Contains(r.Target, StringComparer.Ordinal)
                    || !Valid(r.Outcome, r.Reason))
                    || terminals.Select(r => r.Target).Distinct(StringComparer.Ordinal).Count() != terminals.Length)
                { return Refused("audit-unavailable"); }
                return new(input.Request, input.Sessions.Select(s => terminals.FirstOrDefault(r => r.Target == s) is { } row
                    ? new FleetEndBatchResult(s, row.Outcome, row.Reason is { Length: > 0 } reason ? reason : null) : Missing(s)).ToArray());
            }
            if (rows.Count(r => r.Action == Op && r.Outcome == "reserved") >= 4096)
            { return Refused("journal-full"); }
            // Bind every target before any stop; missing results on replay
            // are uncertainty, never permission to dispatch again.
            if (!audit.Append(Entry(input.Request.ToString(), "reserved", digest)))
            { return Refused("audit-unavailable"); }
            var results = new List<FleetEndBatchResult>();
            var recording = true;
            foreach (var session in input.Sessions)
            {
                if (!recording) { results.Add(Missing(session)); continue; }
                var child = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"{Op}/1|{input.Request}|{session}"))[..16]);
                FleetStopReceipt receipt;
                try { receipt = await stop(caller, new(1, child, input.Grant, session, input.Target)); }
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
                if (!audit.Append(Entry(session, result.Outcome, result.Reason ?? "")))
                { recording = false; result = Missing(session); }
                results.Add(result);
            }
            return new(input.Request, results);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { return Refused("audit-unavailable"); }
        finally { serial.Release(); }
    }
    static bool Valid(string outcome, string? reason) => outcome is "ended" or "already-ended" ? string.IsNullOrEmpty(reason)
        : outcome is "refused" or "unproved" && reason is { Length: > 0 and <= 200 };
}

public sealed partial class FleetStopCommands
{
    FleetEndBatch? batch;
    internal Task<FleetEndBatchReceipt> HandleBatchAsync(AgentCredential caller, FleetEndBatchRequest input) =>
        (batch ??= new(folder, audit, (agent, item) => HandleAsync(agent, JsonSerializer.SerializeToElement(item, ProtocolJson.Options)),
            credentials.IsLive, credentials.PrincipalOf)).HandleAsync(caller, input);
}
