using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Relay;

// The launch-request index messages (roster-launch-request-index.md, L1b; Eng grant Dec 13), behind launchIndexV1. Phase 1 indexes
// only host-originated remote launches, which travel host to host inside an end-to-end channel the relay cannot read, so:
// - launch-index-open: the CALLER's host opens the row for a remote machine before it sends the launch;
// - launch-index-put: the TARGET host updates it for its own machine only, naming the caller device and signed principal;
// - launch-index-get: a host reads its own scope's row by its exact key.
// The relay derives the caller scope key from the authenticated device plus the host's agent principal (trusted only inside that
// device), so no host ever chooses a scope, and any wrong caller, principal, machine or request answers exactly as no row.
public sealed class LaunchIndexIngress
{
    public const string RelayCapability = "launchIndexV1";
    const int MaxPrincipal = 256;
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly TableRoleSeatStore store;
    readonly byte[] scopeKey;
    // Whether the device is admitted on the account's current device roster, asked inside every fenced attempt.
    readonly Func<string, string, CancellationToken, Task<bool>> admitted;

    internal LaunchIndexIngress(TableRoleSeatStore store, byte[] scopeKey, Func<string, string, CancellationToken, Task<bool>> admitted) =>
        (this.store, this.scopeKey, this.admitted) = (store, scopeKey, admitted);

    static readonly Dictionary<string, string[]> Members = new(StringComparer.Ordinal)
    {
        ["launch-index-open"] = ["t", "id", "machine", "requestId", "principal"],
        ["launch-index-put"] = ["t", "id", "machine", "callerDevice", "principal", "requestId", "revision", "outcome", "sessionId", "activationId",
            "permissions", "registered", "sourceRequestId", "changedAt"],
        ["launch-index-get"] = ["t", "id", "machine", "requestId", "sourceRequestId", "principal"],
    };

    public async Task<JsonElement> HandleAsync(string account, string device, string kind, bool pending, JsonElement message, CancellationToken ct = default)
    {
        if (message.ValueKind == JsonValueKind.Object && !RoleSeatIngress.Strict(message, null)) { return Reply(0, pending ? "needs-device-approval" : "bad-request"); }
        var id = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number
            && i.TryGetInt64(out var n) && n > 0 ? n : 0;
        if (pending) { return Reply(id, "needs-device-approval"); }
        if (!await admitted(account, device, ct)) { return Reply(id, "not-allowed"); }
        if (message.ValueKind != JsonValueKind.Object || id == 0 || RoleSeatIngress.Text(message, "t") is not { } op || !Members.TryGetValue(op, out var allowed)
            || !RoleSeatIngress.Strict(message, allowed)) { return Reply(id, "bad-request"); }
        // Phase 1: host-originated remote launches only; a person device opens, updates and reads nothing here.
        if (kind != "host") { return Reply(id, "not-allowed"); }
        var machine = RoleSeatIngress.Text(message, "machine");
        var principal = RoleSeatIngress.Text(message, "principal");
        if (!Device(machine) || message.TryGetProperty("principal", out _) && !Principal(principal)
            || !Optional(message, "sessionId", "activationId", "permissions", "sourceRequestId")) { return Reply(id, "bad-request"); }
        Task<bool> Admitted(CancellationToken t) => admitted(account, device, t);
        var request = RoleSeatIngress.Text(message, "requestId");
        switch (op)
        {
            case "launch-index-open":
                // A local launch (this host as its own target) is out of the index in Phase 1.
                if (machine == device || request is null) { return Reply(id, "bad-request"); }
                return Reply(id, await store.OpenLaunchAsync(account, Scope(account, device, principal), machine!, request, device, Admitted, ct));
            case "launch-index-put":
                // Only the socket's own machine: a host never writes another machine's row.
                if (machine != device) { return Reply(id, "not-allowed"); }
                var caller = RoleSeatIngress.Text(message, "callerDevice");
                if (!Device(caller) || caller == device || request is null || RoleSeatIngress.Long(message, "revision") is not { } revision
                    || RoleSeatIngress.Text(message, "outcome") is not { } outcome || !Flag(message, out var registered) || !When(message, out var changedAt))
                { return Reply(id, "bad-request"); }
                var update = new TableRoleSeatStore.LaunchUpdate(outcome, RoleSeatIngress.Text(message, "sessionId"), RoleSeatIngress.Text(message, "activationId"),
                    RoleSeatIngress.Text(message, "permissions"), registered, RoleSeatIngress.Text(message, "sourceRequestId"), changedAt);
                var put = await store.UpdateLaunchAsync(account, Scope(account, caller!, principal), device, request, revision, update, Admitted, ct);
                // Stale carries the current revision so a restarted target can resume; the key already proved the scope.
                return put is { Error: "stale", Row: { } at } ? JsonSerializer.SerializeToElement(new { t = "launch-index-result", id, error = "stale", revision = at.Revision }, Json)
                    : Reply(id, put);
            default:
                var source = RoleSeatIngress.Text(message, "sourceRequestId");
                if ((request is null) == (source is null)) { return Reply(id, "bad-request"); }
                var scope = Scope(account, device, principal);
                return Reply(id, request is not null ? await store.GetLaunchAsync(account, scope, machine!, request, Admitted, ct)
                    : await store.GetLaunchAliasAsync(account, scope, machine!, source!, Admitted, ct));
        }
    }

    // HMAC under the relay's own key: the same device and principal always give the same opaque scope, and nothing else can.
    string Scope(string account, string device, string? principal) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(scopeKey, Encoding.UTF8.GetBytes(account + "\n" + device + "\n" + (principal ?? ""))));

    static bool Device(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);

    static bool Principal(string? p) => p is { Length: > 0 and <= MaxPrincipal } && p.All(c => c is > ' ' and < (char)127);

    // An optional text member is absent, null or a string: any other type is a bad request, never read as absent.
    static bool Optional(JsonElement m, params string[] names) =>
        names.All(n => !m.TryGetProperty(n, out var v) || v.ValueKind is JsonValueKind.Null || v.ValueKind == JsonValueKind.String && RoleSeatIngress.Text(m, n) is not null);

    // changedAt: absent or null is store time; otherwise an RFC 3339 time (the journal's outcome time). Anything else is bad.
    static bool When(JsonElement m, out DateTimeOffset? value)
    {
        value = null;
        if (!m.TryGetProperty("changedAt", out var c) || c.ValueKind == JsonValueKind.Null) { return true; }
        if (c.ValueKind != JsonValueKind.String || !c.TryGetDateTimeOffset(out var at)) { return false; }
        value = at;
        return true;
    }

    // registered: absent or null is unknown; otherwise exactly true or false. A wrong type is a bad request.
    static bool Flag(JsonElement m, out bool? value)
    {
        value = null;
        if (!m.TryGetProperty("registered", out var r) || r.ValueKind == JsonValueKind.Null) { return true; }
        if (r.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) { return false; }
        value = r.GetBoolean();
        return true;
    }

    static JsonElement Reply(long id, string error) => JsonSerializer.SerializeToElement(new { t = "launch-index-result", id, error }, Json);

    // The view is complete for the requested key only when the answer is found or none; never the scope key or the opener device.
    static JsonElement Reply(long id, TableRoleSeatStore.LaunchResult r)
    {
        if (r.Error is not null) { return Reply(id, r.Error); }
        var row = r.Row;
        return JsonSerializer.SerializeToElement(new
        {
            t = "launch-index-result", id, error = (string?)null, answer = r.Answer,
            view = new { generation = r.Generation, revision = row?.Revision ?? 0, complete = r.Answer is "found" or "none", at = r.At },
            associations = r.Associations,
            request = row is null ? null : new
            {
                requestId = row.RequestId, machine = row.Machine, sourceRequestId = row.SourceRequestId, outcome = row.Outcome, sessionId = row.SessionId,
                activationId = row.ActivationId, permissions = row.Permissions, registered = row.Registered, changedAt = row.ChangedAt, expiresAt = row.ExpiresAt,
                observations = new (string Path, object? Value)[]
                {
                    ("Q.outcome", row.Outcome), ("Q.sourceRequestId", row.SourceRequestId), ("Q.sessionId", row.SessionId),
                    ("Q.activationId", row.ActivationId), ("Q.permissions", row.Permissions), ("Q.registered", row.Registered),
                }.Select(o => new
                {
                    path = o.Path, observedAt = row.ObservedAt, revision = row.Revision, source = row.Source, quality = o.Value is null ? "unknown" : "known",
                    expiresAt = row.ObservedAt + TableRoleSeatStore.ObservationLife,
                }),
            },
        }, Json);
    }
}
