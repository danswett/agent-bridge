using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// Phase 1 role seats (#5764; docs/design/roster-seat-index.md, Eng ruling A Dec 12 2026): the minimal account-scoped seat
// registry that subject custody (#6865) and role-addressed send (#6866) read. A role is a class with several stable seats;
// each seat has at most one active holder, bound under a holder epoch that only advances. Claims are compare-and-swap on that
// epoch, so two claimants can never both win and a stale epoch is refused. No succession, drain, permission or grant checks
// (Phase 2, #6381): this decides only who holds a seat now. In memory and unwired: dark until its consumers land.
public sealed class RoleSeatRegistry(TimeProvider time)
{
    // Claim expiry is at most 60 seconds; only the holder renews it (roster-seat-index.md "Seat fields").
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(60);

    public enum SeatState { Open, Closing, Closed }

    public sealed record Binding(string HolderSessionId, string ActivationId, int HolderEpoch, DateTimeOffset ExpiresAt);

    // Holder is the current binding, if any. Route through ActiveHolder, which applies the registry's own clock.
    // Pending (the durable store, seat succession): a binding that lapsed or was quiesced and has not yet been confirmed stopped,
    // with the host that claimed it. It routes to no one and is admitted nothing, and no other holder may claim the seat until
    // that host confirms the exact binding ended (seat-end) or a person vacates it. Quiesced: a person asked for the handoff, so
    // the pending holder may not take the seat back (after a mere lapse it may). PendingEnded: its host confirmed that binding
    // ended, or a person vacated it; a successor may claim once its lease has also expired by store time. Never set by this
    // in-memory registry.
    public sealed record Seat(string RoleId, string RoleClass, SeatState State, int HolderEpoch, Binding? Holder, Binding? Pending = null, string? PendingHost = null,
        bool Quiesced = false, bool PendingEnded = false)
    {
        internal bool Active(DateTimeOffset now) => State == SeatState.Open && Holder is { } h && h.HolderEpoch == HolderEpoch && now < h.ExpiresAt;
    }

    readonly Dictionary<(string Account, string RoleId), Seat> seats = new();
    readonly object gate = new();
    DateTimeOffset highWater = DateTimeOffset.MinValue;

    // Under the gate. Never earlier than any time already observed, so a clock moved backwards cannot revive a binding.
    DateTimeOffset Now()
    {
        var now = time.GetUtcNow();
        if (now > highWater) { highWater = now; }
        return highWater;
    }

    // Under the gate: an expired binding is dropped at its epoch the first time it is seen, so no later reading revives it.
    Seat Current((string Account, string RoleId) key, DateTimeOffset now)
    {
        var seat = seats[key];
        if (seat.Holder is { } h && now >= h.ExpiresAt) { seats[key] = seat = seat with { Holder = null }; }
        return seat;
    }

    // Null when done, else why not: bad-request, conflict (the seat exists for another class), stale (the caller's epoch is
    // not the seat's, or its binding is gone), held (another holder's binding is still active), closed.
    public string? Open(string account, string roleId, string roleClass)
    {
        if (Invalid(account) || Id(roleId) is not { } id || !LaunchProtocol.IsRole(roleClass)) { return "bad-request"; }
        lock (gate)
        {
            if (seats.TryGetValue((account, id), out var seat))
            { return seat.RoleClass != roleClass ? "conflict" : seat.State == SeatState.Open ? null : "closed"; }
            seats[(account, id)] = new(id, roleClass, SeatState.Open, 0, null);
            return null;
        }
    }

    // Binds a holder at epoch + 1. The caller names the epoch it read; any other epoch is stale, and a still-active binding
    // of another holder is held. The same holder and activation may re-claim at the current epoch, advancing it.
    public string? Claim(string account, string roleId, int epoch, string holderSessionId, string activationId)
    {
        if (Invalid(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation || epoch < 0)
        { return "bad-request"; }
        lock (gate)
        {
            if (!seats.ContainsKey((account, id))) { return "bad-request"; }
            var now = Now();
            var seat = Current((account, id), now);
            if (seat.State != SeatState.Open) { return "closed"; }
            if (seat.Active(now) && seat.Holder is { } current && (current.HolderSessionId != holder || current.ActivationId != activation)) { return "held"; }
            if (epoch != seat.HolderEpoch) { return "stale"; }
            if (seat.HolderEpoch == int.MaxValue) { return "closed"; }
            var next = seat.HolderEpoch + 1;
            seats[(account, id)] = seat with { HolderEpoch = next, Holder = new(holder, activation, next, now + Lease) };
            return null;
        }
    }

    // The current holder at its epoch extends its lease; nothing else does, and an expired binding cannot be revived.
    public string? Renew(string account, string roleId, int epoch, string holderSessionId, string activationId)
    {
        if (Invalid(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation)
        { return "bad-request"; }
        lock (gate)
        {
            if (!seats.ContainsKey((account, id))) { return "bad-request"; }
            var now = Now();
            var seat = Current((account, id), now);
            if (seat.Holder is not { } current || epoch != seat.HolderEpoch || current.HolderSessionId != holder || current.ActivationId != activation
                || !seat.Active(now)) { return "stale"; }
            seats[(account, id)] = seat with { Holder = current with { ExpiresAt = now + Lease } };
            return null;
        }
    }

    // The holder gives the seat up: the epoch advances, so its binding can never route or renew again.
    public string? Release(string account, string roleId, int epoch, string holderSessionId, string activationId)
    {
        if (Invalid(account) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder || Id(activationId) is not { } activation)
        { return "bad-request"; }
        lock (gate)
        {
            if (!seats.ContainsKey((account, id))) { return "bad-request"; }
            var seat = Current((account, id), Now());
            if (seat.Holder is not { } current || epoch != seat.HolderEpoch || current.HolderSessionId != holder || current.ActivationId != activation) { return "stale"; }
            if (seat.HolderEpoch == int.MaxValue) { return "closed"; }
            seats[(account, id)] = seat with { HolderEpoch = seat.HolderEpoch + 1, Holder = null };
            return null;
        }
    }

    // Open -> closing -> closed, never back; a closing or closed seat takes no new claim and routes to no one.
    public string? Close(string account, string roleId, bool final)
    {
        if (Invalid(account) || Id(roleId) is not { } id) { return "bad-request"; }
        lock (gate)
        {
            if (!seats.TryGetValue((account, id), out var seat)) { return "bad-request"; }
            var next = final ? SeatState.Closed : SeatState.Closing;
            if (seat.State == SeatState.Closed || seat.State == SeatState.Closing && !final) { return seat.State == next ? null : "closed"; }
            seats[(account, id)] = seat with { State = next };
            return null;
        }
    }

    public Seat? Read(string account, string roleId)
    {
        if (Invalid(account) || Id(roleId) is not { } id) { return null; }
        lock (gate) { return seats.ContainsKey((account, id)) ? Current((account, id), Now()) : null; }
    }

    // The binding that routes now: an open seat's unexpired holder at the seat's epoch, else null.
    public Binding? ActiveHolder(string account, string roleId)
    {
        if (Invalid(account) || Id(roleId) is not { } id) { return null; }
        lock (gate)
        {
            if (!seats.ContainsKey((account, id))) { return null; }
            var now = Now();
            var seat = Current((account, id), now);
            return seat.Active(now) ? seat.Holder : null;
        }
    }

    // One account's seats, optionally one class, in roleId order. Never another account's.
    public IReadOnlyList<Seat> List(string account, string? roleClass = null)
    {
        if (Invalid(account)) { return []; }
        lock (gate)
        {
            var now = Now();
            return [.. seats.Keys.Where(k => k.Account == account).ToArray().Select(k => Current(k, now))
                .Where(s => roleClass is null || s.RoleClass == roleClass).OrderBy(s => s.RoleId, StringComparer.Ordinal)];
        }
    }

    static bool Invalid(string? account) => string.IsNullOrEmpty(account);

    static string? Id(string? text)
    {
        if (text is null) { return null; }
        try { return RoleId.Parse(text, "roleId").Value; }
        catch (RosterFormatException) { return null; }
    }
}
