using System.Text.Json;
using AgentBridge.Protocol;
using Seat = AgentBridge.Relay.RoleSeatRegistry.Seat;

namespace AgentBridge.Relay;

// The roleSeatsV1 relay messages (docs/design/roster-seats-phase1.md "Wire" and "Visibility", accepted by Eng): additive,
// strict and dark. Every message needs an admitted device of the account; a pending device is refused before any read.
// Reads are open to any admitted device; claim, renew, release, end and kill to a host, for a session that host publishes
// (renew, release and end only from the host the binding was claimed from);
// open to a person device or a host (owner, Dec 12: hosts open catalog seats at launch); close and unkill to a person device.
// Replies carry seat state only, never the holder's host device. Phase 1: no
// permission checks beyond admission and device kind (#6381). Not registered or advertised until wired.
public sealed class RoleSeatIngress
{
    public const string RelayCapability = "roleSeatsV1";
    static readonly HashSet<string> PersonKinds = ["app", "pwa", "phone"];
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    readonly TableRoleSeatStore store;
    // Whether this host device publishes the session (its registry rows), so a host acts only for its own sessions.
    readonly Func<string, string, string, bool> hosts;
    // Whether the device is admitted on the account's current device roster (not pending or removed), asked fresh.
    readonly Func<string, string, CancellationToken, Task<bool>> admitted;

    // Both checks run inside every fence-ordered mutation attempt, not once before it (roster-seats-phase1.md: capture F, then
    // verify admission, then commit; repeat after a conflict), so a revocation that commits first is always seen.
    internal RoleSeatIngress(TableRoleSeatStore store, Func<string, string, string, bool> hosts, Func<string, string, CancellationToken, Task<bool>> admitted) =>
        (this.store, this.hosts, this.admitted) = (store, hosts, admitted);

    static readonly Dictionary<string, string[]> Members = new(StringComparer.Ordinal)
    {
        ["seat-read"] = ["t", "id", "roleId", "roleClass"],
        ["seat-claim"] = ["t", "id", "roleId", "epoch", "holderSessionId", "activationId"],
        ["seat-renew"] = ["t", "id", "roleId", "epoch", "holderSessionId", "activationId"],
        ["seat-release"] = ["t", "id", "roleId", "epoch", "holderSessionId", "activationId"],
        ["seat-end"] = ["t", "id", "roleId", "epoch", "holderSessionId", "activationId"],
        ["seat-kill"] = ["t", "id", "killEpoch"],
        ["seat-open"] = ["t", "id", "roleId", "roleClass"],
        ["seat-close"] = ["t", "id", "roleId", "final"],
        ["seat-unkill"] = ["t", "id"],
    };

    public async Task<JsonElement> HandleAsync(string account, string device, string kind, bool pending, JsonElement message, CancellationToken ct = default)
    {
        // Every member name must decode before any lookup by name: an unpaired surrogate escape is a bad request, not a throw.
        if (message.ValueKind == JsonValueKind.Object && !Strict(message, null)) { return Reply(0, pending ? "needs-device-approval" : "bad-request"); }
        var id = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number
            && i.TryGetInt64(out var n) && n > 0 ? n : 0;
        if (pending) { return Reply(id, "needs-device-approval"); }
        // Every message, reads included, comes from a device admitted now; a removed one never reaches the store (Phase 1 Wire).
        if (!await admitted(account, device, ct)) { return Reply(id, "not-allowed"); }
        if (message.ValueKind != JsonValueKind.Object || id == 0 || Text(message, "t") is not { } op || !Members.TryGetValue(op, out var allowed)
            || !Strict(message, allowed)) { return Reply(id, "bad-request"); }
        var host = kind == "host";
        var person = PersonKinds.Contains(kind);
        string? roleId = Text(message, "roleId"), roleClass = Text(message, "roleClass");
        string? holder = Text(message, "holderSessionId"), activation = Text(message, "activationId");
        var epoch = Int(message, "epoch");
        Task<bool> Admitted(CancellationToken t) => admitted(account, device, t);
        switch (op)
        {
            case "seat-read":
                // A filter that is present must be valid; it never silently widens to the whole account. One filter at a time.
                if (message.TryGetProperty("roleId", out _) && roleId is null || message.TryGetProperty("roleClass", out _) && roleClass is null
                    || roleId is not null && roleClass is not null) { return Reply(id, "bad-request"); }
                return roleId is not null
                    ? await One(id, store.ReadAsync(account, null, ct, Admitted), roleId)
                    : Reply(id, await store.ReadAsync(account, roleClass, ct, Admitted));
            case "seat-claim" or "seat-renew" or "seat-release" or "seat-end":
                if (!host) { return Reply(id, "not-allowed"); }
                if (roleId is null || holder is null || activation is null || epoch is not { } e) { return Reply(id, "bad-request"); }
                async Task<bool> Hosting(CancellationToken t) => await admitted(account, device, t) && hosts(account, device, holder);
                return Reply(id, op switch
                {
                    "seat-claim" => await store.ClaimAsync(account, roleId, e, holder, activation, device, Hosting, ct),
                    "seat-renew" => await store.RenewAsync(account, roleId, e, holder, activation, Hosting, ct, device),
                    _ => await store.ReleaseAsync(account, roleId, e, holder, activation, Hosting, ct, device),
                });
            case "seat-kill":
                if (!host) { return Reply(id, "not-allowed"); }
                return Long(message, "killEpoch") is { } kill ? Reply(id, await store.KillAsync(account, device, kill, Admitted, ct)) : Reply(id, "bad-request");
            case "seat-open":
                if (!person && !host) { return Reply(id, "not-allowed"); }
                return roleId is null || roleClass is null ? Reply(id, "bad-request") : Reply(id, await store.OpenAsync(account, roleId, roleClass, Admitted, ct));
            case "seat-close":
                if (!person) { return Reply(id, "not-allowed"); }
                return roleId is null || !message.TryGetProperty("final", out var final) || final.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                    ? Reply(id, "bad-request") : Reply(id, await store.CloseAsync(account, roleId, final.GetBoolean(), Admitted, ct));
            default:
                return person ? Reply(id, await store.UnkillAsync(account, Admitted, ct)) : Reply(id, "not-allowed");
        }
    }

    async Task<JsonElement> One(long id, Task<TableRoleSeatStore.Result> read, string roleId)
    {
        var result = await read;
        if (result.Error is not null) { return Reply(id, result); }
        var seat = result.Seats!.FirstOrDefault(s => s.RoleId == roleId);
        return seat is null ? Reply(id, "bad-request") : Reply(id, new TableRoleSeatStore.Result(null, seat));
    }

    // Seat state only (roster-seats-phase1.md "Visibility"); the host device is never carried.
    static object View(Seat seat) => new
    {
        roleId = seat.RoleId, roleClass = seat.RoleClass, state = seat.State.ToString().ToLowerInvariant(), holderEpoch = seat.HolderEpoch,
        binding = seat.Holder is { } h
            ? (object)new { state = "active", holderSessionId = h.HolderSessionId, activationId = h.ActivationId, expiresAt = h.ExpiresAt }
            : new { state = "noHolder" },
    };

    static JsonElement Reply(long id, string error) => JsonSerializer.SerializeToElement(new { t = "seat-result", id, error }, Json);

    static JsonElement Reply(long id, TableRoleSeatStore.Result result) => JsonSerializer.SerializeToElement(new
    {
        t = "seat-result", id, error = result.Error,
        seat = result.Seat is { } s ? View(s) : null,
        seats = result.Seats?.Select(View).ToArray(),
    }, Json);

    // Only listed members, each once. A member name that is not valid UTF-16 (an unpaired surrogate escape) is a bad request.
    internal static bool Strict(JsonElement message, string[]? allowed)
    {
        try
        {
            var names = message.EnumerateObject().Select(p => p.Name).ToList();
            return (allowed is null || names.All(allowed.Contains)) && names.Distinct(StringComparer.Ordinal).Count() == names.Count;
        }
        catch (InvalidOperationException) { return false; }
    }

    internal static string? Text(JsonElement m, string name)
    {
        if (!m.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) { return null; }
        try { return v.GetString(); }
        catch (InvalidOperationException) { return null; }
    }

    static int? Int(JsonElement m, string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;
    internal static long? Long(JsonElement m, string name) => m.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : null;
}
