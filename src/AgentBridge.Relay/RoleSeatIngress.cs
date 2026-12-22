using System.Text.Json;
using AgentBridge.Protocol;
using Seat = AgentBridge.Relay.RoleSeatRegistry.Seat;
using static AgentBridge.Relay.SubjectCustodyRegistry;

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
    internal RoleSeatIngress(TableRoleSeatStore store, Func<string, string, string, bool> hosts, Func<string, string, CancellationToken, Task<bool>> admitted,
        int listBudget = AgentBridge.Transport.Wire.MaxFrame) =>
        (this.store, this.hosts, this.admitted, this.listBudget) = (store, hosts, admitted, listBudget);

    // The largest custody-list reply, in UTF-8 bytes: a client closes its connection on a bigger frame (Wire.MaxFrame).
    readonly int listBudget;

    static readonly string[] CustodyChange = ["t", "id", "roleClass", "subject", "roleId", "epoch", "holderSessionId", "activationId", "revision"];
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
        ["seat-quiesce"] = ["t", "id", "roleId"],
        ["seat-vacate"] = ["t", "id", "roleId", "epoch", "holderSessionId", "activationId"],
        ["custody-read"] = ["t", "id", "roleClass", "subject"],
        ["custody-list"] = ["t", "id", "roleClass"],
        ["custody-assign"] = CustodyChange,
        ["custody-renew"] = CustodyChange,
        ["custody-release"] = CustodyChange,
    };

    // #6865 slice 3: the custody messages, answered only by a relay with a seat store. A relay advertising roleSeatsV1 without this
    // refuses them as unknown, so a client sends custody-* only where it sees subjectCustodyV1.
    public const string CustodyCapability = "subjectCustodyV1";

    public async Task<JsonElement> HandleAsync(string account, string device, string kind, bool pending, JsonElement message, CancellationToken ct = default)
    {
        // Every member name must decode before any lookup by name: an unpaired surrogate escape is a bad request, not a throw.
        if (message.ValueKind == JsonValueKind.Object && !Strict(message, null)) { return Reply(0, pending ? "needs-device-approval" : "bad-request"); }
        // A custody message is answered as custody-result throughout, refusals included; anything else as seat-result.
        var custodyOp = message.ValueKind == JsonValueKind.Object && Text(message, "t") is { } named && named.StartsWith("custody-", StringComparison.Ordinal);
        JsonElement Early(long early, string error) => custodyOp ? CustodyReply(early, new(error)) : Reply(early, error);
        var id = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.Number
            && i.TryGetInt64(out var n) && n > 0 ? n : 0;
        if (pending) { return Early(id, "needs-device-approval"); }
        // Every message, reads included, comes from a device admitted now; a removed one never reaches the store (Phase 1 Wire).
        if (!await admitted(account, device, ct)) { return Early(id, "not-allowed"); }
        if (message.ValueKind != JsonValueKind.Object || id == 0 || Text(message, "t") is not { } op || !Members.TryGetValue(op, out var allowed)
            || !Strict(message, allowed)) { return Early(id, "bad-request"); }
        var host = kind == "host";
        var person = PersonKinds.Contains(kind);
        string? roleId = Text(message, "roleId"), roleClass = Text(message, "roleClass");
        string? holder = Text(message, "holderSessionId"), activation = Text(message, "activationId");
        var epoch = Int(message, "epoch");
        Task<bool> Admitted(CancellationToken t) => admitted(account, device, t);
        if (custodyOp) { return await CustodyAsync(op, id, account, device, host, message, roleId, roleClass, holder, activation, epoch, Admitted, ct); }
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
                // An ended session is unpublished, so its seat-end needs only the admitted claiming host (the store matches the host).
                async Task<bool> Hosting(CancellationToken t) => await admitted(account, device, t) && hosts(account, device, holder);
                return Reply(id, op switch
                {
                    "seat-claim" => await store.ClaimAsync(account, roleId, e, holder, activation, device, Hosting, ct),
                    "seat-renew" => await store.RenewAsync(account, roleId, e, holder, activation, Hosting, ct, device),
                    _ => await store.ReleaseAsync(account, roleId, e, holder, activation, op == "seat-end" ? Admitted : Hosting, ct, device, ended: op == "seat-end"),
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
            // Succession (owner, Dec 13 19:27): a person quiesces a holder for a handoff, or confirms a pending holder stopped.
            case "seat-quiesce" or "seat-vacate":
                if (!person) { return Reply(id, "not-allowed"); }
                if (roleId is null) { return Reply(id, "bad-request"); }
                if (op == "seat-quiesce") { return Reply(id, await store.QuiesceAsync(account, roleId, Admitted, ct)); }
                return holder is null || activation is null || epoch is not { } v ? Reply(id, "bad-request")
                    : Reply(id, await store.VacateAsync(account, roleId, v, holder, activation, Admitted, ct));
            default:
                return person ? Reply(id, await store.UnkillAsync(account, Admitted, ct)) : Reply(id, "not-allowed");
        }
    }

    async Task<JsonElement> One(long id, Task<TableRoleSeatStore.Result> read, string roleId)
    {
        var result = await read;
        if (result.Error is not null) { return Reply(id, result); }
        var seat = result.Seats!.FirstOrDefault(s => s.RoleId == roleId);
        return seat is null ? Reply(id, "bad-request") : Reply(id, new TableRoleSeatStore.Result(null, seat, Loads: result.Loads));
    }

    // #6865 slice 3: custody-read is any admitted device's; assign, renew and release are a host's, for a session it publishes that
    // holds the seat now (the store checks the exact binding and that this host claimed it). Phase 1: no permission beyond that.
    async Task<JsonElement> CustodyAsync(string op, long id, string account, string device, bool host, JsonElement message, string? roleId, string? roleClass,
        string? holder, string? activation, int? epoch, Func<CancellationToken, Task<bool>> admittedNow, CancellationToken ct)
    {
        // The roster projection (#6865 slice 4): every custody record of this account, or of one class, for any admitted device. A
        // class that is present must be valid: it never silently widens to the whole account.
        if (op == "custody-list")
        {
            if (message.TryGetProperty("roleClass", out _) && roleClass is null) { return CustodyReply(id, new("bad-request")); }
            var listed = CustodyReply(id, await store.ListCustodyAsync(account, roleClass, admittedNow, ct));
            // Whole or not at all: a list too big for one frame is refused (narrow it by class), never cut short, since a key
            // missing from a cut list would read as a proven no-match.
            return System.Text.Encoding.UTF8.GetByteCount(listed.GetRawText()) > listBudget ? CustodyReply(id, new("too-many")) : listed;
        }
        if (roleClass is null || !message.TryGetProperty("subject", out var raw) || ParseSubject(raw) is not { } subject)
        { return CustodyReply(id, new("bad-request")); }
        if (op == "custody-read") { return CustodyReply(id, await store.ResolveCustodyAsync(account, roleClass, subject, admittedNow, ct)); }
        if (!host) { return CustodyReply(id, new("not-allowed")); }
        if (roleId is null || holder is null || activation is null || epoch is not { } e || Long(message, "revision") is not { } revision)
        { return CustodyReply(id, new("bad-request")); }
        async Task<bool> Hosting(CancellationToken t) => await admitted(account, device, t) && hosts(account, device, holder);
        return CustodyReply(id, op switch
        {
            "custody-assign" => await store.AssignCustodyAsync(account, roleClass, subject, roleId, e, holder, activation, revision, device, Hosting, ct),
            "custody-renew" => await store.RenewCustodyAsync(account, roleClass, subject, roleId, e, holder, activation, revision, device, Hosting, ct),
            _ => await store.ReleaseCustodyAsync(account, roleClass, subject, roleId, e, holder, activation, revision, device, Hosting, ct),
        });
    }

    // `{kind:pr|issue, provider, repository, number}` or `{kind:lane, namespace, key}`: exactly those members, each once.
    static Subject? ParseSubject(JsonElement s)
    {
        if (s.ValueKind != JsonValueKind.Object || !Strict(s, null)) { return null; }
        return Text(s, "kind") switch
        {
            "lane" when Strict(s, ["kind", "namespace", "key"]) && Text(s, "namespace") is { } space && Text(s, "key") is { } key => Subject.Lane(space, key),
            "pr" or "issue" when Strict(s, ["kind", "provider", "repository", "number"]) && Text(s, "provider") is { } provider
                && Text(s, "repository") is { } repository && Int(s, "number") is { } number => Subject.Work(Text(s, "kind")!, provider, repository, number),
            _ => null,
        };
    }

    static object SubjectView(Subject s) => s.Kind == "lane"
        ? new { kind = s.Kind, @namespace = s.Namespace, key = s.Key }
        : new { kind = s.Kind, provider = s.Provider, repository = s.Repository, number = s.Number };

    // Custody state only (roster-seats-phase1.md "Visibility"): roleClass, subject, roleId, state, revision and expiresAt.
    static JsonElement CustodyReply(long id, TableRoleSeatStore.CustodyResult result) => JsonSerializer.SerializeToElement(new
    {
        t = "custody-result", id, error = result.Error,
        outcome = result.Outcome switch { Outcome.Assigned => "assigned", Outcome.NoMatch => "noMatch", Outcome.Unknown => "unknown", _ => null },
        custody = result.Custody is { } c ? CustodyView(c) : null,
        // custody-list: the whole account's (or class's) records at one store read, so a key absent here is a proven no-match then.
        records = result.Records?.Select(CustodyView).ToList(),
    }, Json);

    // Custody fields only (roster-seats-phase1.md "Visibility"); never the host device, holder or binding proofs.
    static object CustodyView(Custody c) => new
    {
        roleClass = c.RoleClass, subject = SubjectView(c.Subject), roleId = c.RoleId, state = c.State.ToString().ToLowerInvariant(),
        revision = c.Revision, expiresAt = c.ExpiresAt,
    };

    // Seat state only (roster-seats-phase1.md "Visibility"); the host device is never carried.
    // `load` (S.load, roster-seat-index.md) only where it is known: assignedSubjects from the same view; queuedMessages is not
    // counted yet, so it is absent (unknown), never zero.
    static object View(Seat seat, IReadOnlyDictionary<string, int?>? loads = null) => new
    {
        roleId = seat.RoleId, roleClass = seat.RoleClass, state = seat.State.ToString().ToLowerInvariant(), holderEpoch = seat.HolderEpoch,
        binding = seat.Holder is { } h
            ? (object)new { state = "active", holderSessionId = h.HolderSessionId, activationId = h.ActivationId, expiresAt = h.ExpiresAt }
            // Pending stop proof (succession): it routes to no one; the seat waits for its host's seat-end or a person's vacate.
            : seat.Pending is { } p ? new { state = "quiescing", holderSessionId = p.HolderSessionId, activationId = p.ActivationId, epoch = p.HolderEpoch }
            : new { state = "noHolder" },
        load = loads?.GetValueOrDefault(seat.RoleId) is { } assigned ? new { assignedSubjects = assigned } : null,
    };

    static JsonElement Reply(long id, string error) => JsonSerializer.SerializeToElement(new { t = "seat-result", id, error }, Json);

    static JsonElement Reply(long id, TableRoleSeatStore.Result result) => JsonSerializer.SerializeToElement(new
    {
        t = "seat-result", id, error = result.Error,
        seat = result.Seat is { } s ? View(s, result.Loads) : null,
        seats = result.Seats?.Select(s => View(s, result.Loads)).ToArray(),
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
