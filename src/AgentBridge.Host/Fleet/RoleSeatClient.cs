using System.Collections.Concurrent;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Host.Fleet;

// The host's side of roleSeatsV1 (#6866 step 4): a session launched into a catalog role claims that role's seat, opening it if
// it does not exist yet (owner, Dec 12), and this client renews the binding every 20 seconds, inside the 60-second lease, until
// the session ends. It answers "unavailable" while there is no relay offering roleSeatsV1. A claim is refused "not-allowed"
// until this host's published registry carries the session, so the launch hook retries it after publication. A binding is
// given up only when it is lost for good (stale, closed, killed) or when no renewal has succeeded for a whole lease; a
// "not-allowed" renewal (the registry not yet republished after a reconnect) is retried, never treated as loss.
public sealed class RoleSeatClient : IRoleSeatClient, IDisposable
{
    public const string Capability = "roleSeatsV1";
    public static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(20);
    // The relay's seat lease (RoleSeatRegistry.Lease).
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);
    // The relay answers at most this many seat requests in flight per connection; more are refused unavailable at once.
    const int MaxInFlight = 2;

    // Ending: seat-end was asked for and not yet confirmed; it is no longer renewed, and EndAsync retries it.
    // RenewSent: the renewal in flight. MaybeRenewedAt: when the latest renewal whose outcome stayed unknown (no reply, or
    // "unknown") came back; it may have extended the relay's lease up to then, and a later refusal does not undo that.
    sealed record Binding(string RoleId, string SessionId, string ActivationId, int Epoch, DateTimeOffset RenewedAt, bool Ending = false,
        DateTimeOffset? RenewSent = null, DateTimeOffset? MaybeRenewedAt = null, string RoleClass = "")
    {
        // A whole lease has passed since the last renewal that did or may have reached the relay.
        public bool Lapsed(DateTimeOffset now) =>
            now - new[] { RenewedAt, RenewSent ?? RenewedAt, MaybeRenewedAt ?? RenewedAt }.Max() >= Lease;
    }

    readonly ConcurrentDictionary<string, Binding> held = new(StringComparer.Ordinal);
    // Sessions whose end was asked for, by role: never taken back automatically afterwards, whatever a late renewal reply says.
    readonly ConcurrentDictionary<(string RoleId, string SessionId), byte> ended = new();
    // Claim and end of one role run one at a time, so an end waits for a claim in flight and then ends what it bound.
    readonly ConcurrentDictionary<string, SemaphoreSlim> gates = new(StringComparer.Ordinal);
    readonly SemaphoreSlim inFlight = new(MaxInFlight, MaxInFlight);
    int renewing;
    readonly TimeProvider time;
    readonly Action<string>? log;
    readonly ITimer timer;
    // Test seam: answers a request in place of the relay connection.
    readonly Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send;
    // Test seam with send: the connection now attached and its account, in place of the relay's.
    internal Func<(object Connection, string Account)?>? Connection { get; init; }
    RelayClient? relay;

    public RoleSeatClient(TimeProvider? time = null, Action<string>? log = null) : this(time, log, null) { }

    internal RoleSeatClient(TimeProvider? time, Action<string>? log, Func<Func<long, object>, CancellationToken, Task<JsonElement?>>? send)
    {
        this.time = time ?? TimeProvider.System;
        this.log = log;
        this.send = send;
        timer = this.time.CreateTimer(_ => _ = RenewAllAsync(), null, RenewEvery, RenewEvery);
    }

    public void Attach(RelayClient? connection) => Volatile.Write(ref relay, connection);

    // #6866 slice 3: the canonical roleId of the one seat this session holds here now (not ending, not lapsed), recorded as a
    // launch's leadRoleId. None when it holds none or more than one: a lead is never guessed. The one seat must also have a
    // confirmed renewal within a lease: unanswered or in-flight renewals keep a binding for cleanup, never verify a lead (#8256 read).
    public string? HeldBy(string sessionId)
    {
        var now = time.GetUtcNow();
        var live = held.Values.Where(b => string.Equals(b.SessionId, sessionId, StringComparison.OrdinalIgnoreCase) && !b.Ending && !b.Lapsed(now))
            .ToArray();
        return live is [var b] && now - b.RenewedAt < Lease && RoleSeatId.IsCanonical(b.RoleId) ? b.RoleId : null;
    }

    public async Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default)
    {
        var roleId = RoleSeatId.For(roleName);
        var gate = Gate(roleId);
        await gate.WaitAsync(ct);
        // A deliberate claim (the launch hook): only the automatic take-back after a loss honours an earlier end.
        try { ended.TryRemove((roleId, sessionId), out _); return await ClaimLockedAsync(roleId, roleClass, sessionId, activationId, ct); }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return new("unavailable", roleId, 0); }
        finally { gate.Release(); }
    }

    SemaphoreSlim Gate(string roleId) => gates.GetOrAdd(roleId, _ => new SemaphoreSlim(1, 1));

    async Task<SeatClaim> ClaimLockedAsync(string roleId, string roleClass, string sessionId, string activationId, CancellationToken ct)
    {
        var opened = await RequestAsync(id => new { t = "seat-open", id, roleId, roleClass }, ct);
        if (Error(opened) is { } refused) { return new(refused, roleId, 0); }
        // A claim names the epoch it saw; a race with another claim or a removal is stale, so read and try once more.
        for (var attempt = 0; ; attempt++)
        {
            var read = await RequestAsync(id => new { t = "seat-read", id, roleId }, ct);
            if (Error(read) is { } unread) { return new(unread, roleId, 0); }
            var seat = read!.Value.GetProperty("seat");
            var epoch = seat.GetProperty("holderEpoch").GetInt32();
            var binding = seat.GetProperty("binding");
            if (binding.GetProperty("state").GetString() == "active" && binding.GetProperty("holderSessionId").GetString() == sessionId
                && binding.GetProperty("activationId").GetString() == activationId)
            {
                // Adopted only if this host can renew it: the relay checks that this host claimed it and still hosts the session.
                var renewed = await RequestAsync(id => new { t = "seat-renew", id, roleId, epoch, holderSessionId = sessionId, activationId }, ct);
                if (Error(renewed) is { } foreign) { return new(foreign, roleId, 0); }
                held[roleId] = new(roleId, sessionId, activationId, epoch, time.GetUtcNow(), RoleClass: roleClass);
                return new(null, roleId, epoch);
            }
            var claimed = await RequestAsync(id => new { t = "seat-claim", id, roleId, epoch, holderSessionId = sessionId, activationId }, ct);
            if (Error(claimed) is not { } failed)
            {
                var now = claimed!.Value.GetProperty("seat").GetProperty("holderEpoch").GetInt32();
                held[roleId] = new(roleId, sessionId, activationId, now, time.GetUtcNow(), RoleClass: roleClass);
                return new(null, roleId, now);
            }
            if (failed != "stale" || attempt == 1) { return new(failed, roleId, 0); }
        }
    }

    // Who holds the role now, by the relay's store time; the holder's host is never shown (resolve it from the fleet registry).
    public Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default) => ReadIdAsync(RoleSeatId.For(roleName), ct);

    public async Task<SeatHolder> ReadIdAsync(string roleId, CancellationToken ct = default)
    {
        var read = await RequestAsync(id => new { t = "seat-read", id, roleId }, ct);
        if (Error(read) is { } refused) { return new(refused, roleId, null, 0); }
        try
        {
            var seat = read!.Value.GetProperty("seat");
            var binding = seat.GetProperty("binding");
            return new(null, roleId, binding.GetProperty("state").GetString() == "active" ? binding.GetProperty("holderSessionId").GetString() : null,
                seat.GetProperty("holderEpoch").GetInt32());
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return new("unavailable", roleId, null, 0); }
    }

    public async Task<SeatList> ReadAllAsync(CancellationToken ct = default)
    {
        var read = await RequestAsync(id => new { t = "seat-read", id }, ct);
        if (Error(read) is { } refused) { return new(refused, []); }
        try
        {
            return new(null, read!.Value.GetProperty("seats").EnumerateArray().Select(s =>
            {
                var binding = s.GetProperty("binding");
                var state = binding.GetProperty("state").GetString()!;
                return new SeatView(s.GetProperty("roleId").GetString()!, s.GetProperty("roleClass").GetString()!, s.GetProperty("state").GetString()!,
                    state, state == "active" ? binding.GetProperty("holderSessionId").GetString() : null);
            }).ToList());
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException or NullReferenceException) { return new("unavailable", []); }
    }

    // The session ended: its binding is removed (seat-end), the stop proof a successor waits for (succession). The binding ended
    // is the relay's own record of this session's binding, active or pending after a lapse or quiesce, read afresh, never this
    // host's memory of it, which a lost reply or a lapse can leave behind. Until the relay confirms it, EndAsync can be called again.
    public async Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default)
    {
        var roleId = RoleSeatId.For(roleName);
        var gate = Gate(roleId);
        // Marked before the wait, so a take-back already queued for the gate sees the end was asked for.
        ended[(roleId, sessionId)] = 0;
        await gate.WaitAsync(ct);
        try
        {
            ended[(roleId, sessionId)] = 0; // again: a claim queued ahead of this end clears it
            if (held.TryGetValue(roleId, out var b) && b.SessionId == sessionId) { Change(b, current => current with { Ending = true }); }
            var read = await RequestAsync(id => new { t = "seat-read", id, roleId }, ct);
            if (Error(read) is { } unread) { return unread; }
            var seat = read!.Value.GetProperty("seat");
            var binding = seat.GetProperty("binding");
            var state = binding.GetProperty("state").GetString();
            if (state is not ("active" or "quiescing") || binding.GetProperty("holderSessionId").GetString() != sessionId) { Forget(roleId, sessionId); return "stale"; }
            var epoch = state == "active" ? seat.GetProperty("holderEpoch").GetInt32() : binding.GetProperty("epoch").GetInt32();
            var activationId = binding.GetProperty("activationId").GetString();
            var error = Error(await RequestAsync(id => new { t = "seat-end", id, roleId, epoch, holderSessionId = sessionId, activationId }, ct));
            if (error is null or "stale" or "closed") { Forget(roleId, sessionId); }
            return error;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return "unavailable"; }
        finally { gate.Release(); }
    }

    void Forget(string roleId, string sessionId)
    {
        if (held.TryGetValue(roleId, out var b) && b.SessionId == sessionId) { held.TryRemove(new(roleId, b)); }
    }

    internal async Task RenewAllAsync()
    {
        // One pass at a time: a slow relay never stacks renewals. Within a pass the seats renew concurrently, bounded by the
        // relay's in-flight cap, so one slow reply does not use up another seat's lease.
        if (Interlocked.Exchange(ref renewing, 1) == 1) { return; }
        try
        {
            // An end never confirmed is forgotten here once its lease has passed (the relay holds it pending by then); EndAsync's
            // retry reads it from the relay.
            foreach (var b in held.Values.Where(b => b.Ending)) { Change(b, current => current.Lapsed(time.GetUtcNow()) ? null : current); }
            await Task.WhenAll(held.Values.Where(b => !b.Ending).Select(RenewAsync));
        }
        finally { Volatile.Write(ref renewing, 0); }
    }

    async Task RenewAsync(Binding b)
    {
        // Timed when handed to the connection, not when queued behind the in-flight limit.
        var started = default(DateTimeOffset);
        var (reply, sent) = await SendAsync(id => new { t = "seat-renew", id, roleId = b.RoleId, epoch = b.Epoch, holderSessionId = b.SessionId, activationId = b.ActivationId }, default,
            () => { started = time.GetUtcNow(); Change(b, current => current with { RenewSent = started }); });
        var error = Error(reply);
        var now = time.GetUtcNow();
        // Sent and unanswered, or answered unknown, may still have renewed at the relay: keep counting it. A refusal, or a request
        // that never left, did not.
        var ambiguous = sent && reply is null || error == "unknown";
        // A renewal that succeeded counts even if the binding began ending meanwhile: the relay's lease was extended.
        if (error is null) { Change(b, current => current with { RenewedAt = now, RenewSent = null }); return; }
        // Only a binding this reply itself removes is lost here; one already gone (ended, or replaced) is not this reply's.
        var wasHeld = held.TryGetValue(b.RoleId, out var before) && before.SessionId == b.SessionId && before.ActivationId == b.ActivationId && before.Epoch == b.Epoch;
        // Lost for good: another holder or a removal, the seat closed, or the account killed. A refusal that can pass (not-allowed
        // while the registry is republished, unavailable, busy) is retried until a whole lease has gone without a renewal.
        if (Change(b, current => current with
            {
                RenewSent = null,
                // The relay sets a renewed lease from when it processes the request, at the latest when its outcome came back.
                MaybeRenewedAt = ambiguous && (current.MaybeRenewedAt is not { } maybe || maybe < now) ? now : current.MaybeRenewedAt,
            } is var next && (error is "stale" or "closed" or "killed" || next.Lapsed(now)) ? null : next) is null)
        {
            log?.Invoke($"role seat: binding lost ({error})");
            // Not ended by the session: taken back once if it only lapsed (a quiesced or otherwise held seat refuses that, and the
            // session runs unseated; its end still ends the pending binding from the relay's record). Never after its end was asked for.
            if (wasHeld && error != "killed" && b.RoleClass.Length > 0)
            {
                var gate = Gate(b.RoleId);
                await gate.WaitAsync();
                try
                {
                    if (!held.ContainsKey(b.RoleId) && !ended.ContainsKey((b.RoleId, b.SessionId)))
                    { await ClaimLockedAsync(b.RoleId, b.RoleClass, b.SessionId, b.ActivationId, default); }
                }
                catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { }
                finally { gate.Release(); }
            }
        }
    }

    // Applies change to the role's current binding if it is still the same binding (role, session, activation, epoch), retrying
    // against concurrent updates; null removes it. Returns the binding as left, or null when it is gone or was replaced.
    Binding? Change(Binding same, Func<Binding, Binding?> change)
    {
        while (held.TryGetValue(same.RoleId, out var current) && current.SessionId == same.SessionId
            && current.ActivationId == same.ActivationId && current.Epoch == same.Epoch)
        {
            var next = change(current);
            if (next is null ? held.TryRemove(new(same.RoleId, current)) : next == current || held.TryUpdate(same.RoleId, next, current)) { return next; }
        }
        return null;
    }

    async Task<JsonElement?> RequestAsync(Func<long, object> message, CancellationToken ct, string? alsoNeeds = null, RelayClient? on = null) =>
        (await SendAsync(message, ct, alsoNeeds: alsoNeeds, on: on)).Reply;

    (object Connection, string Account)? Current() =>
        send is not null ? Connection?.Invoke() : Volatile.Read(ref relay) is { } r ? (r, r.AccountId) : null;

    // #6865 slice 4b: custody first (roster-custody-index.md). Assigned resolves only that seat's current holder; anything the
    // relay cannot confirm is unknown. Needs a relay offering subjectCustodyV1 as well as roleSeatsV1.
    public async Task<CustodyHolder> ResolveCustodyAsync(string roleClass, JsonElement subject, CancellationToken ct = default)
    {
        const string Custody = "subjectCustodyV1";
        // Both reads go on one connection, for one account (gpt #7216 P1): a relay replaced between or during them (another account,
        // or a reconnect) makes the answer unknown rather than one account's custody joined to another's seat.
        if (Current() is not { Account.Length: > 0 } pinned) { return new("unavailable", "unknown", null, null, 0, 0); }
        var on = pinned.Connection as RelayClient;
        bool Same() => Current() is { } now && ReferenceEquals(now.Connection, pinned.Connection) && now.Account == pinned.Account;
        var read = await RequestAsync(id => new { t = "custody-read", id, roleClass, subject }, ct, Custody, on);
        if (!Same()) { return new("unavailable", "unknown", null, null, 0, 0); }
        if (Error(read) is { } refused) { return new(refused, "unknown", null, null, 0, 0); }
        try
        {
            var r = read!.Value;
            var outcome = r.GetProperty("outcome").GetString();
            var custody = r.TryGetProperty("custody", out var c) && c.ValueKind == JsonValueKind.Object ? c : (JsonElement?)null;
            var roleId = custody?.GetProperty("roleId").GetString();
            var revision = custody?.GetProperty("revision").GetInt64() ?? 0;
            if (outcome is not ("assigned" or "noMatch")) { return new(null, "unknown", roleId, null, 0, revision); }
            if (outcome == "noMatch") { return new(null, outcome, roleId, null, 0, revision, pinned.Account, Same); }
            if (roleId is null) { return new("unavailable", "unknown", null, null, 0, revision); }
            var seatRead = await RequestAsync(id => new { t = "seat-read", id, roleId }, ct, on: on);
            if (!Same()) { return new("unavailable", "unknown", null, null, 0, 0); }
            if (Error(seatRead) is { } seatRefused) { return new(seatRefused, "assigned", roleId, null, 0, revision); }
            var seat = seatRead!.Value.GetProperty("seat");
            var binding = seat.GetProperty("binding");
            return new(null, "assigned", roleId, binding.GetProperty("state").GetString() == "active" ? binding.GetProperty("holderSessionId").GetString() : null,
                seat.GetProperty("holderEpoch").GetInt32(), revision, pinned.Account, Same);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return new("unavailable", "unknown", null, null, 0, 0); }
    }

    // A class's seats and their S.load, read together in one store view (seat-read by roleClass); anything malformed is unavailable.
    public async Task<ClassSeats> ReadClassAsync(string roleClass, CancellationToken ct = default)
    {
        var read = await RequestAsync(id => new { t = "seat-read", id, roleClass }, ct);
        if (Error(read) is { } refused) { return new(refused, []); }
        try
        {
            return new(null, [.. read!.Value.GetProperty("seats").EnumerateArray().Select(s =>
            {
                var binding = s.GetProperty("binding");
                var load = s.TryGetProperty("load", out var l) && l.ValueKind == JsonValueKind.Object ? l : (JsonElement?)null;
                int? Count(string name) => load is { } x && x.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : null;
                return new ClassSeat(s.GetProperty("roleId").GetString() ?? throw new FormatException(),
                    s.GetProperty("roleClass").GetString() == roleClass && s.GetProperty("state").GetString() == "open",
                    binding.GetProperty("state").GetString() == "active" ? binding.GetProperty("holderSessionId").GetString() : null,
                    s.GetProperty("holderEpoch").GetInt32(), Count("assignedSubjects"), Count("queuedMessages"));
            })]);
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { return new("unavailable", []); }
    }

    // Sent: the request was handed to a connection, so a missing reply leaves its outcome unknown.
    // on: send on exactly this connection, not whichever is attached when the request is made.
    async Task<(JsonElement? Reply, bool Sent)> SendAsync(Func<long, object> message, CancellationToken ct, Action? handedOff = null, string? alsoNeeds = null,
        RelayClient? on = null)
    {
        await inFlight.WaitAsync(ct);
        var sent = false;
        try
        {
            if (send is not null) { sent = true; handedOff?.Invoke(); return (await send(message, ct), true); }
            if ((on ?? Volatile.Read(ref relay)) is not { } r || !r.Capabilities.Contains(Capability) || alsoNeeds is not null && !r.Capabilities.Contains(alsoNeeds)) { return (null, false); }
            sent = true;
            handedOff?.Invoke();
            return (await r.SeatRequestAsync(message, ct), true);
        }
        catch (Exception e) when (e is TimeoutException or IOException or System.Net.WebSockets.WebSocketException or ObjectDisposedException
            || e is OperationCanceledException && !ct.IsCancellationRequested) { return (null, sent); }
        finally { inFlight.Release(); }
    }

    // A seat-result always carries error, null or a code; anything else is not a confirmation of anything.
    static string? Error(JsonElement? reply) => reply is not { ValueKind: JsonValueKind.Object } r || !r.TryGetProperty("error", out var e) ? "unavailable"
        : e.ValueKind switch { JsonValueKind.Null => null, JsonValueKind.String => e.GetString(), _ => "unavailable" };

    public void Dispose() => timer.Dispose();
}