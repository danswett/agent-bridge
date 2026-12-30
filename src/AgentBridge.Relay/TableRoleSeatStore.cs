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
// and a removal already committed is a no-op. Phase 1: no grants or permission (#6381). Not registered: dark.
// Succession (owner, Dec 13 19:27; Eng ruling the same evening): a lapsed lease is not proof the holder stopped. A binding
// that expires, or that a person quiesces, becomes Pending: its epoch advances (the old holder's writes are refused), it routes
// and is admitted nothing, and only the same holder from the same host may take the seat back until the stop is proven: the
// claiming host ends that exact binding (seat-end) or a person vacates it. Then a successor claims at a strictly higher epoch;
// the seat and its custody stay. Nothing is inferred from silence.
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
            // A pending binding's own execution (session and activation) may take it back after a mere lapse from its host, never once
            // quiesced or ended; anyone else (a new activation too) waits for the stop proof and its lease to expire by store time.
            if (seat.Pending is { } pending && (pending.HolderSessionId == holder && pending.ActivationId == activation
                    ? seat.Quiesced || seat.PendingEnded || seat.PendingHost != hostDevice
                    : !(seat.PendingEnded && s.Now >= pending.ExpiresAt)))
            { return new("held", seat); }
            if (epoch != seat.HolderEpoch) { return new("stale", seat); }
            // A held epoch always leaves room for its removal (+1), so no removal is ever blocked by overflow.
            if (seat.HolderEpoch >= int.MaxValue - 1) { return new("closed", seat); }
            var next = seat with { HolderEpoch = seat.HolderEpoch + 1, Holder = new(holder, activation, seat.HolderEpoch + 1, s.Now + RoleSeatRegistry.Lease),
                Pending = null, PendingHost = null, Quiesced = false, PendingEnded = false };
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

    // The holder gives up its seat, or its host reports the session ended (seat-end, ended): only the exact binding is removed.
    // Only an end is a pending binding's stop proof; a release of one is stale.
    public Task<Result> ReleaseAsync(string account, string roleId, int epoch, string holderSessionId, string activationId, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default, string? hostDevice = null, bool ended = false)
    {
        if (Bad(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation)
        { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            var seat = row.Seat;
            // The stop proof: the host that claimed a pending binding confirms that exact binding ended. The epoch already advanced;
            // a successor may claim once the binding's lease has also expired by store time.
            if (ended && seat.Holder is null && seat.Pending is { } pending && pending.HolderSessionId == holder && pending.ActivationId == activation
                && pending.HolderEpoch == epoch && (hostDevice is null || seat.PendingHost == hostDevice))
            {
                if (seat.PendingEnded) { return new(null, seat); }
                var stopped = seat with { PendingEnded = true };
                writes.Add(Update(stopped, null, row.ETag));
                return new(null, stopped);
            }
            if (seat.Holder is not { } current || epoch != seat.HolderEpoch || current.HolderSessionId != holder || current.ActivationId != activation
                || hostDevice is not null && row.HostDevice != hostDevice) { return new("stale", seat); }
            if (seat.HolderEpoch == int.MaxValue) { return new("closed", seat); }
            var next = Vacated(seat);
            writes.Add(Update(next, null, row.ETag));
            return new(null, next);
        }, ct, authorized);
    }

    // A host removed from the device roster: every binding its sessions hold or left pending is settled (Eng ruling, #7238): the
    // person's removal stands as its stop proof, but a holder that may still be running keeps the seat until its lease expires by
    // store time, and the generation advances.
    // Call only after the roster revocation is persisted (roster-seats-phase1.md, "Kill linearization").
    public Task<Result> RevokeHostAsync(string account, string hostDevice, CancellationToken ct = default)
    {
        if (Bad(account) || string.IsNullOrEmpty(hostDevice)) { return Refused("bad-request"); }
        return Mirrored(account, ct, RunAsync(account, (s, rows, writes, setFence) =>
        {
            foreach (var row in rows.Values.Where(r => r.Seat.Holder is not null && r.HostDevice == hostDevice))
            { writes.Add(Update(Lapsed(row.Seat, hostDevice) with { Quiesced = true, PendingEnded = true }, null, row.ETag)); }
            foreach (var row in rows.Values.Where(r => r.Seat.Holder is null && r.Seat.PendingHost == hostDevice && !(r.Seat.Quiesced && r.Seat.PendingEnded)))
            { writes.Add(Update(row.Seat with { Quiesced = true, PendingEnded = true }, null, row.ETag)); }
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

    // A person starts a handoff: the active binding is quiesced (Pending, epoch + 1): no route, no admission, no renewal, and no
    // successor until its host confirms it ended or the person vacates it.
    public Task<Result> QuiesceAsync(string account, string roleId, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id) { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            if (row.Seat.Holder is null)
            {
                if (row.Seat.Pending is null) { return new("no-holder", row.Seat); }
                if (row.Seat.Quiesced) { return new(null, row.Seat); }
                // Already pending after a lapse: quiesced now, so its holder can no longer take it back.
                var marked = row.Seat with { Quiesced = true };
                writes.Add(Update(marked, null, row.ETag));
                return new(null, marked);
            }
            if (row.Seat.HolderEpoch == int.MaxValue) { return new("closed", row.Seat); }
            var quiesced = Lapsed(row.Seat, row.HostDevice) with { Quiesced = true };
            writes.Add(Update(quiesced, null, row.ETag));
            return new(null, quiesced);
        }, ct, authorized);
    }

    // A person confirms a pending binding's holder stopped (it never will say so itself: its host is gone, or it was started by
    // hand); the seat may then be claimed by a successor. Never inferred from silence. The person names the exact pending binding
    // they confirmed, so a retry after a conflict never confirms another one.
    public Task<Result> VacateAsync(string account, string roleId, int epoch, string holderSessionId, string activationId, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation)
        { return Refused("bad-request"); }
        return RunAsync(account, (s, rows, writes) =>
        {
            if (!rows.TryGetValue(id, out var row)) { return new("bad-request"); }
            if (row.Seat.Pending is not { } pending || pending.HolderSessionId != holder || pending.ActivationId != activation || pending.HolderEpoch != epoch)
            { return new("stale", row.Seat); }
            if (row.Seat.PendingEnded && row.Seat.Quiesced) { return new(null, row.Seat); }
            // The person's confirmation stands for the host's: ended, and no take-back; the lease still has to expire.
            var vacated = row.Seat with { PendingEnded = true, Quiesced = true };
            writes.Add(Update(vacated, null, row.ETag));
            return new(null, vacated);
        }, ct, authorized);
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
    public async Task<(string? Error, Binding? Holder)> ActiveHolderAsync(string account, string roleId, CancellationToken ct = default)
    {
        if (Bad(account) || Id(roleId) is not { } id) { return ("bad-request", null); }
        var result = await RunAsync(account, (s, rows, writes) => rows.TryGetValue(id, out var row) ? new(null, Routing(row.Seat, s.Now, s.Fence)) : new("bad-request"), ct);
        return (result.Error, result.Seat?.Holder);
    }

    static Seat Vacated(Seat seat) => seat with { HolderEpoch = seat.HolderEpoch + 1, Holder = null, Pending = null, PendingHost = null, Quiesced = false, PendingEnded = false };

    // An active binding whose stop is not proven: removed from routing at a new epoch, kept as Pending with its claiming host.
    static Seat Lapsed(Seat seat, string? hostDevice) =>
        seat with { HolderEpoch = seat.HolderEpoch + 1, Holder = null, Pending = seat.Holder, PendingHost = hostDevice, Quiesced = false, PendingEnded = false };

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
                // Every expired binding is seen as lapsed (Pending, epoch + 1), deterministically; at most MaxExpiriesPerWrite are
                // written now, the rest by later operations. A seat the decision writes carries the advance in its own write.
                if (row.Seat.Holder is { } h && s.Now >= h.ExpiresAt)
                {
                    var lapsed = Lapsed(row.Seat, row.HostDevice);
                    if (expiries.Count < MaxExpiriesPerWrite) { expiries.Add(Update(lapsed, null, row.ETag)); }
                    row = row with { Seat = lapsed, HostDevice = null };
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
        if (seat.Pending is { } p)
        {
            entity["pendingSessionId"] = p.HolderSessionId; entity["pendingActivationId"] = p.ActivationId; entity["pendingEpoch"] = p.HolderEpoch;
            entity["pendingExpiresAt"] = p.ExpiresAt; entity["pendingHostDevice"] = seat.PendingHost; entity["pendingQuiesced"] = seat.Quiesced; entity["pendingEnded"] = seat.PendingEnded;
        }
        return entity;
    }

    static Row Read(TableEntity e)
    {
        var epoch = e.GetInt32("holderEpoch") ?? 0;
        var holder = e.GetString("holderSessionId") is { } session && e.GetString("activationId") is { } activation && e.GetDateTimeOffset("expiresAt") is { } until
            ? new Binding(session, activation, epoch, until) : null;
        var state = Enum.TryParse<SeatState>(e.GetString("state"), out var parsed) ? parsed : SeatState.Closed;
        var pending = e.GetString("pendingSessionId") is { } ps && e.GetString("pendingActivationId") is { } pa && e.GetInt32("pendingEpoch") is { } pe
            && e.GetDateTimeOffset("pendingExpiresAt") is { } px ? new Binding(ps, pa, pe, px) : null;
        return new(new(e.RowKey[Prefix.Length..], e.GetString("roleClass") ?? "", state, epoch, holder, pending, pending is null ? null : e.GetString("pendingHostDevice"),
            pending is not null && (e.GetBoolean("pendingQuiesced") ?? false), pending is not null && (e.GetBoolean("pendingEnded") ?? false)),
            e.GetString("hostDevice"), e.ETag);
    }

    static bool Bad(string? account) => string.IsNullOrEmpty(account);

    static string? Id(string? text)
    {
        if (text is null) { return null; }
        try { return RoleId.Parse(text, "roleId").Value; }
        catch (RosterFormatException) { return null; }
    }
}
