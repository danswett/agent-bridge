using Azure;
using Azure.Data.Tables;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Seat = AgentBridge.Relay.RoleSeatRegistry.Seat;
using SeatState = AgentBridge.Relay.RoleSeatRegistry.SeatState;
using Binding = AgentBridge.Relay.RoleSeatRegistry.Binding;
using static AgentBridge.Relay.RoleSeatFence;

namespace AgentBridge.Relay;

// The durable Phase 1 seat store (docs/design/roster-seats-phase1.md, accepted by Eng; build step 2): RoleSeatRegistry's rules
// on the account fence. Every transition is one F-ordered transaction, leases use the store's time, and each transition that
// removes a holder (release, end, host revocation, kill, expiry) advances the seat's epoch, so an old epoch can never come
// back. Expired bindings are committed as removals the first time an operation sees them, a bounded number per transaction,
// and a removal already committed is a no-op. Phase 1: no grants, permission or succession (#6381). Not registered: dark.
// A mutation's `authorized` check runs after F is captured and before each decision, the retry after a lost race included, so
// a caller's admission or hosting that a revocation committed first is seen before anything commits.
internal sealed partial class TableRoleSeatStore(RoleSeatFence fence)
{
    // The account kill, for review-record writes (review-records.md); unreadable counts as killed.
    internal Task<bool> KilledAsync(string account, CancellationToken ct = default) => fence.KilledAsync(account, ct);
    // Mirrors kill state and authority version onto the review-record fence after every kill, unkill and host revocation (gpt #7379
    // and #7288 P1s). Each completes only once mirrored; a failed mirror answers unavailable and the retry (a no-op here) mirrors again.
    internal Func<string, CancellationToken, Task<bool>>? AuthorityChanged { get; set; }
    // The kill state and the authority version, for that mirror; null when F cannot be read.
    internal Task<(bool Killed, long Version)?> AuthorityStateAsync(string account, CancellationToken ct = default) => fence.AuthorityStateAsync(account, ct);

    internal const int MaxSeats = 64;
    // Expired bindings committed per transaction: bounded so a read stays one small write, whatever the account holds.
    internal const int MaxExpiriesPerWrite = 8;
    const string Prefix = "S~";

    sealed record Row(Seat Seat, string? HostDevice, ETag ETag);

    // Outcome codes as RoleSeatRegistry, plus killed, too-many, and the fence's busy, unavailable and unknown.
    // Loads (seat reads only): S.load.assignedSubjects by roleId, read in the same view as the seats; a null value is unknown.
    internal sealed record Result(string? Error, Seat? Seat = null, IReadOnlyList<Seat>? Seats = null, IReadOnlyDictionary<string, int?>? Loads = null);

    public Task<Result> OpenAsync(string account, string roleId, string roleClass, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id || !LaunchProtocol.IsRole(roleClass)) { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (rows.TryGetValue(id, out var row))
            { return new(row.Seat.RoleClass != roleClass ? "conflict" : row.Seat.State == SeatState.Open ? null : "closed", row.Seat); }
            if (rows.Count >= MaxSeats) { return new("too-many"); }
            var seat = new Seat(id, roleClass, SeatState.Open, 0, null);
            writes.Add(new(TableTransactionActionType.Add, Entity(seat, null)));
            return new(null, seat);
        }, ct, authorized);
    }

    public Task<Result> ClaimAsync(string account, string roleId, int epoch, string holderSessionId, string activationId, string hostDevice, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation
            || epoch < 0 || string.IsNullOrEmpty(hostDevice)) { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (s.Fence.Killed) { return new("killed"); }
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            var seat = row.Seat;
            if (seat.State != SeatState.Open) { return new("closed", seat); }
            if (seat.Holder is { } current && (current.HolderSessionId != holder || current.ActivationId != activation || row.HostDevice != hostDevice))
            { return new("held", seat); }
            if (epoch != seat.HolderEpoch) { return new("stale", seat); }
            // A held epoch always leaves room for its removal (+1), so no removal is ever blocked by overflow.
            if (seat.HolderEpoch >= int.MaxValue - 1) { return new("closed", seat); }
            var next = seat with { HolderEpoch = seat.HolderEpoch + 1, Holder = new(holder, activation, seat.HolderEpoch + 1, s.Now + RoleSeatRegistry.Lease) };
            writes.Add(Update(next, hostDevice, row.ETag));
            return new(null, next);
        }, ct, authorized);
    }

    // hostDevice, when given, must be the host the binding was claimed from: another host publishing the same session ID cannot
    // renew or release it.
    public Task<Result> RenewAsync(string account, string roleId, int epoch, string holderSessionId, string activationId, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default, string? hostDevice = null)
    {
        if (Bad(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation)
        { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (s.Fence.Killed) { return new("killed"); }
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            var seat = row.Seat;
            if (seat.Holder is not { } current || epoch != seat.HolderEpoch || current.HolderSessionId != holder || current.ActivationId != activation
                || seat.State != SeatState.Open || hostDevice is not null && row.HostDevice != hostDevice) { return new("stale", seat); }
            // Never earlier than the lease already written.
            var until = s.Now + RoleSeatRegistry.Lease > current.ExpiresAt ? s.Now + RoleSeatRegistry.Lease : current.ExpiresAt;
            var next = seat with { Holder = current with { ExpiresAt = until } };
            writes.Add(Update(next, row.HostDevice, row.ETag));
            return new(null, next);
        }, ct, authorized);
    }

    // The holder gives up its seat, or its host reports the session ended (seat-end): only the exact binding is removed.
    public Task<Result> ReleaseAsync(string account, string roleId, int epoch, string holderSessionId, string activationId, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default, string? hostDevice = null)
    {
        if (Bad(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation)
        { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            var seat = row.Seat;
            if (seat.Holder is not { } current || epoch != seat.HolderEpoch || current.HolderSessionId != holder || current.ActivationId != activation
                || hostDevice is not null && row.HostDevice != hostDevice) { return new("stale", seat); }
            if (seat.HolderEpoch == int.MaxValue) { return new("closed", seat); }
            var next = Vacated(seat);
            writes.Add(Update(next, null, row.ETag));
            return new(null, next);
        }, ct, authorized);
    }

    // A host removed from the device roster: every seat its sessions hold is vacated, and the generation advances.
    // Call only after the roster revocation is persisted (roster-seats-phase1.md, "Kill linearization").
    public Task<Result> RevokeHostAsync(string account, string hostDevice, CancellationToken ct = default)
    {
        if (Bad(account) || string.IsNullOrEmpty(hostDevice)) { return Refused("bad-request"); }
        return Mirrored(account, ct, RunAsync(account, (s, rows, writes, setFence) =>
        {
            foreach (var row in rows.Values.Where(r => r.Seat.Holder is not null && r.HostDevice == hostDevice))
            { writes.Add(Update(Vacated(row.Seat), null, row.ETag)); }
            setFence(s.Fence with { Generation = s.Fence.Generation + 1, AuthorityVersion = s.Fence.AuthorityVersion + 1 });
            return new(null);
        }, ct));
    }

    // The account kill issued by one host (hostDevice, the sending socket's device) with that host's kill epoch. Kill epochs are
    // host-local (LiteKill: the host's clock or its last epoch + 1), so each is compared only with that host's last applied one:
    // an equal or older epoch from the same host, retried or delayed, is a no-op and cannot undo an unkill, while a new kill from
    // any host applies whatever other hosts' clocks say. Applying vacates every held seat and refuses claims and renewals until a
    // person unkills.
    public Task<Result> KillAsync(string account, string hostDevice, long killEpoch, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || string.IsNullOrEmpty(hostDevice) || killEpoch <= 0) { return Refused("bad-request"); }
        return Mirrored(account, ct, RunAsync(account, (s, rows, writes, setFence) =>
        {
            if (killEpoch <= s.Fence.KillEpochs.GetValueOrDefault(hostDevice)) { return new(null); }
            foreach (var row in rows.Values.Where(r => r.Seat.Holder is not null))
            { writes.Add(Update(Vacated(row.Seat), null, row.ETag)); }
            setFence(s.Fence with { Generation = s.Fence.Generation + 1, Killed = true, KillEpochs = s.Fence.KillEpochs.SetItem(hostDevice, killEpoch), AuthorityVersion = s.Fence.AuthorityVersion + 1 });
            return new(null);
        }, ct, authorized));
    }

    // A person clears the kill; every host's watermark stays, so an old kill cannot apply again.
    public Task<Result> UnkillAsync(string account, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account)) { return Refused("bad-request"); }
        return Mirrored(account, ct, RunAsync(account, (s, rows, writes, setFence) =>
        {
            if (s.Fence.Killed) { setFence(s.Fence with { Killed = false, AuthorityVersion = s.Fence.AuthorityVersion + 1 }); }
            return new(null);
        }, ct, authorized));
    }

    async Task<Result> Mirrored(string account, CancellationToken ct, Task<Result> change)
    {
        var result = await change;
        if (result.Error is not null || AuthorityChanged is not { } mirror) { return result; }
        bool mirrored;
        try { mirrored = await mirror(account, ct); }
        catch (Exception e) when (e is RequestFailedException or TimeoutException) { mirrored = false; }
        return mirrored ? result : result with { Error = "unavailable" };
    }

    // Open -> closing -> closed, never back. A closing or closed seat takes no claim and routes to no one.
    public Task<Result> CloseAsync(string account, string roleId, bool final, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id) { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            var seat = row.Seat;
            var target = final ? SeatState.Closed : SeatState.Closing;
            if (seat.State == SeatState.Closed || seat.State == SeatState.Closing && !final) { return new(seat.State == target ? null : "closed", seat); }
            var next = seat with { State = target };
            writes.Add(Update(next, row.HostDevice, row.ETag));
            return new(null, next);
        }, ct, authorized);
    }

    // One account's seats, optionally one class; never another account's. Holders are shown only while they route.
    // A read may commit expiries, so it takes the same per-attempt admission check as any mutation.
    public Task<Result> ReadAsync(string account, string? roleClass = null, CancellationToken ct = default, Func<CancellationToken, Task<bool>>? authorized = null)
    {
        if (Bad(account) || roleClass is not null && !LaunchProtocol.IsRole(roleClass)) { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes, setFence, custody) =>
        {
            var loads = Loads(rows.Keys, custody, s.Now, s.Fence.SeenAt, out var expirySeen);
            // A custody expiry seen for the first time is committed (F's SeenAt), as by custody operations, so an earlier store
            // time can never make that record assigned, or this count known, again.
            if (expirySeen) { setFence(s.Fence); }
            return new(null, Seats: [.. rows.Values.Select(r => Routing(r.Seat, s.Now, s.Fence))
                .Where(seat => roleClass is null || seat.RoleClass == roleClass).OrderBy(seat => seat.RoleId, StringComparer.Ordinal)], Loads: loads);
        }, ct, authorized, withCustody: true);
    }

    // S.load.assignedSubjects (roster-seat-index.md, roster-custody-index.md): each seat's distinct assigned, unexpired custody keys,
    // from the same fenced read as the seat. An assigned record past its expiry without a release makes that seat's count unknown,
    // and an unreadable custody row makes every count unknown: never zero. Released records never count.
    static IReadOnlyDictionary<string, int?> Loads(IEnumerable<string> seats, IReadOnlyList<TableEntity>? custody, DateTimeOffset now, DateTimeOffset seenAt,
        out bool expirySeen)
    {
        expirySeen = false;
        var unreadable = false;
        var loads = seats.ToDictionary(id => id, int? (_) => 0, StringComparer.Ordinal);
        foreach (var row in custody ?? [])
        {
            SubjectCustodyRegistry.Custody c;
            try { c = ReadCustody(row); }
            catch (Exception e) when (e is RequestFailedException or System.Text.Json.JsonException or InvalidOperationException or FormatException)
            { unreadable = true; continue; } // keep scanning: a later row's expiry is still committed
            if (c.State != SubjectCustodyRegistry.CustodyState.Assigned) { continue; }
            if (c.ExpiresAt <= now && seenAt < c.ExpiresAt) { expirySeen = true; }
            if (!loads.TryGetValue(c.RoleId, out var n) || n is null) { continue; }
            loads[c.RoleId] = now < c.ExpiresAt ? n + 1 : null;
        }
        return unreadable ? loads.Keys.ToDictionary(id => id, int? (_) => null, StringComparer.Ordinal) : loads;
    }

    // S1 send admission (roster-seats-phase1.md "Sends", Eng ruling S1): a role-addressed send is admitted by a transaction that
    // rewrites F, so it is strictly ordered with every end, kill and revocation: no send is admitted to a holder after its
    // removal commits, and a send is already started once its admission commits. Anything short of a committed admission
    // (killed, closed, no active holder, busy, unknown store time, unavailable store) refuses; there is no unadmitted fallback.
    // A role-addressed send names the binding it resolved and sealed its capsule for (epoch, holder session, host): only that
    // exact binding, still active, is admitted, else stale and the sender resolves again. authorized is the sender's admission,
    // asked in each fenced attempt.
    public async Task<(string? Error, Binding? Holder)> AdmitAsync(string account, string roleId, CancellationToken ct = default,
        int? epoch = null, string? holderSessionId = null, string? hostDevice = null, Func<CancellationToken, Task<bool>>? authorized = null)
    {
        if (Bad(account) || Id(roleId) is not { } id) { return ("bad-request", null); }
        if (epoch is not null && (Id(holderSessionId) is null || string.IsNullOrEmpty(hostDevice))) { return ("bad-request", null); }
        var result = await RunAsync(account, (s, rows, writes, setFence) =>
        {
            if (s.Fence.Killed) { return new("killed"); }
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            if (row.Seat.State != SeatState.Open) { return new("closed", row.Seat); }
            if (Routing(row.Seat, s.Now, s.Fence).Holder is not { } holder) { return new("no-holder", row.Seat); }
            if (epoch is { } e && (row.Seat.HolderEpoch != e || holder.HolderSessionId != Id(holderSessionId) || row.HostDevice != hostDevice))
            { return new("stale", row.Seat); }
            setFence(s.Fence);
            return new(null, row.Seat);
        }, ct, authorized);
        return (result.Error, result.Error is null ? result.Seat?.Holder : null);
    }

    // The binding that routes now, by store time, or null.
    // The routing holder with the host device that claimed it, for review read-all (a session ID another host publishes is not it).
    internal async Task<(string Session, int Epoch, string HostDevice)?> ActiveHolderHostAsync(string account, string roleId, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id) { return null; }
        string? host = null;
        var result = await RunAsync(account, (s, rows, writes) =>
        {
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            host = row.HostDevice;
            return new(null, Routing(row.Seat, s.Now, s.Fence));
        }, ct);
        return result.Error is null && result.Seat?.Holder is { } h && host is not null ? (h.HolderSessionId, h.HolderEpoch, host) : null;
    }

    public async Task<(string? Error, Binding? Holder)> ActiveHolderAsync(string account, string roleId, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id) { return ("bad-request", null); }
        var result = await RunAsync(account, (s, rows, writes) => rows.TryGetValue(id, out var row) ? new(null, Routing(row.Seat, s.Now, s.Fence)) : new("bad-request"), ct);
        return (result.Error, result.Seat?.Holder);
    }

    static Seat Vacated(Seat seat) => seat with { HolderEpoch = seat.HolderEpoch + 1, Holder = null };

    // A reader sees a holder only while it can route: open seat, unexpired by store time, account not killed.
    static Seat Routing(Seat seat, DateTimeOffset now, Fence f) =>
        !f.Killed && seat.State == SeatState.Open && seat.Holder is { } h && now < h.ExpiresAt ? seat : seat with { Holder = null };

    Task<Result> RunAsync(string account, Func<Snapshot, IReadOnlyDictionary<string, Row>, List<TableTransactionAction>, Result> decide, CancellationToken ct,
        Func<CancellationToken, Task<bool>>? authorized = null) =>
        RunAsync(account, (s, rows, writes, _, _) => decide(s, rows, writes), ct, authorized);

    Task<Result> RunAsync(string account, Func<Snapshot, IReadOnlyDictionary<string, Row>, List<TableTransactionAction>, Action<Fence>, Result> decide,
        CancellationToken ct, Func<CancellationToken, Task<bool>>? authorized = null) =>
        RunAsync(account, (s, rows, writes, setFence, _) => decide(s, rows, writes, setFence), ct, authorized);

    // Each decision first commits up to MaxExpiriesPerWrite expired bindings it sees as removals (epoch + 1), then decides on
    // the seats as they are after those removals. Re-running after a committed expiry finds no expired binding: idempotent.
    // withCustody: the custody rows are read in the same view too (seat reads' loads), raw; other decisions read seats only.
    async Task<Result> RunAsync(string account, Func<Snapshot, IReadOnlyDictionary<string, Row>, List<TableTransactionAction>, Action<Fence>, IReadOnlyList<TableEntity>?, Result> decide,
        CancellationToken ct, Func<CancellationToken, Task<bool>>? authorized = null, bool withCustody = false)
    {
        var (status, result) = await fence.RunAsync(account, withCustody ? [Prefix, CustodyPrefix] : [Prefix], s =>
        {
            var rows = new Dictionary<string, Row>(StringComparer.Ordinal);
            var expiries = new List<TableTransactionAction>();
            var custody = withCustody ? s.Rows.Values.Where(e => e.RowKey.StartsWith(CustodyPrefix, StringComparison.Ordinal)).ToList() : null;
            foreach (var entity in s.Rows.Values.Where(e => e.RowKey.StartsWith(Prefix, StringComparison.Ordinal)).OrderBy(e => e.RowKey, StringComparer.Ordinal))
            {
                var row = Read(entity);
                // Every expired binding is seen as vacated, deterministically; at most MaxExpiriesPerWrite are written now, the
                // rest by later operations. A seat the decision writes carries the advance in its own write.
                if (row.Seat.Holder is { } h && s.Now >= h.ExpiresAt)
                {
                    var vacated = Vacated(row.Seat);
                    if (expiries.Count < MaxExpiriesPerWrite) { expiries.Add(Update(vacated, null, row.ETag)); }
                    row = row with { Seat = vacated, HostDevice = null };
                }
                rows[row.Seat.RoleId] = row;
            }
            var writes = new List<TableTransactionAction>();
            Fence? next = null;
            var answer = decide(s, rows, writes, f => next = f, custody);
            // A row the decision writes already carries the expiry's epoch advance; keep one action per row.
            var written = writes.Select(w => ((TableEntity)w.Entity).RowKey).ToHashSet(StringComparer.Ordinal);
            writes.AddRange(expiries.Where(e => !written.Contains(((TableEntity)e.Entity).RowKey)));
            return new Decision<Result>(answer, writes, next);
        }, ct, authorized);
        return status switch
        {
            Status.Committed or Status.ReadOnly => result!,
            Status.Busy => new("busy"),
            Status.NotAllowed => new("not-allowed"),
            Status.Unknown => new("unknown"),
            _ => new("unavailable"),
        };
    }

    static Task<Result> Refused(string error) => Task.FromResult(new Result(error));

    static TableTransactionAction Update(Seat seat, string? hostDevice, ETag etag) =>
        new(TableTransactionActionType.UpdateReplace, Entity(seat, hostDevice), etag);

    static TableEntity Entity(Seat seat, string? hostDevice)
    {
        var entity = new TableEntity("", Prefix + seat.RoleId)
        {
            ["roleClass"] = seat.RoleClass, ["state"] = seat.State.ToString(), ["holderEpoch"] = seat.HolderEpoch,
        };
        if (seat.Holder is { } h)
        {
            entity["holderSessionId"] = h.HolderSessionId; entity["activationId"] = h.ActivationId;
            entity["expiresAt"] = h.ExpiresAt; entity["hostDevice"] = hostDevice;
        }
        return entity;
    }

    static Row Read(TableEntity e)
    {
        var epoch = e.GetInt32("holderEpoch") ?? 0;
        var holder = e.GetString("holderSessionId") is { } session && e.GetString("activationId") is { } activation && e.GetDateTimeOffset("expiresAt") is { } until
            ? new Binding(session, activation, epoch, until) : null;
        var state = Enum.TryParse<SeatState>(e.GetString("state"), out var parsed) ? parsed : SeatState.Closed;
        return new(new(e.RowKey[Prefix.Length..], e.GetString("roleClass") ?? "", state, epoch, holder), e.GetString("hostDevice"), e.ETag);
    }

    static bool Bad(string? account) => string.IsNullOrEmpty(account);

    static string? Id(string? text)
    {
        if (text is null) { return null; }
        try { return RoleId.Parse(text, "roleId").Value; }
        catch (RosterFormatException) { return null; }
    }
}
