using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using Azure;
using Azure.Data.Tables;
using static AgentBridge.Relay.RoleSeatFence;
using static AgentBridge.Relay.RoleSeatRegistry;
using static AgentBridge.Relay.SubjectCustodyRegistry;

namespace AgentBridge.Relay;

// Subject custody on the seat table (#6865 slice 2; roster-seats-phase1.md rows `C~<roleClass>~<subject key>`, "Custody is bound
// to the holder"): the durable form of SubjectCustodyRegistry, which stays the in-memory test form. Each change is one F-ordered
// transaction that also reads the seat: only the seat's active binding (epoch, holder session, activation, and its claiming host
// when given) may assign, renew or release, so a delayed request from an old holder is stale even on the same host. Revisions
// only advance (compare-and-swap), leases use store time, an expired assignment reads unknown (never unowned) and records are
// never deleted. Phase 1: no grants or succession (#6381). Dark: no relay message reaches it yet.
internal sealed partial class TableRoleSeatStore
{
    internal const int MaxCustody = 1024;
    const string CustodyPrefix = "C~";

    internal sealed record CustodyResult(string? Error, Custody? Custody = null, Outcome? Outcome = null, IReadOnlyList<Custody>? Records = null);

    sealed record CustodyRow(Custody Custody, ETag ETag);

    public Task<CustodyResult> AssignCustodyAsync(string account, string roleClass, Subject subject, string roleId, int epoch, string holderSessionId,
        string activationId, long revision, string? hostDevice = null, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default) =>
        CustodyChange(account, roleClass, subject, roleId, epoch, holderSessionId, activationId, revision, hostDevice, authorized, ct, (now, id, current) =>
        {
            if (current?.Custody is { State: CustodyState.Assigned } c && c.RoleId != id && now < c.ExpiresAt) { return new("held", c); }
            if (revision != (current?.Custody.Revision ?? 0) || revision == long.MaxValue) { return new("stale", current?.Custody); }
            return new(null, new Custody(roleClass, subject, id, CustodyState.Assigned, revision + 1, now + SubjectCustodyRegistry.Lease));
        });

    // The assigned seat's current binding at the current revision extends the lease, never shortening it; expired is never revived.
    public Task<CustodyResult> RenewCustodyAsync(string account, string roleClass, Subject subject, string roleId, int epoch, string holderSessionId,
        string activationId, long revision, string? hostDevice = null, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default) =>
        CustodyChange(account, roleClass, subject, roleId, epoch, holderSessionId, activationId, revision, hostDevice, authorized, ct, (now, id, current) =>
            current?.Custody is { State: CustodyState.Assigned } c && c.RoleId == id && c.Revision == revision && now < c.ExpiresAt
                ? new(null, c with { ExpiresAt = now + SubjectCustodyRegistry.Lease > c.ExpiresAt ? now + SubjectCustodyRegistry.Lease : c.ExpiresAt })
                : new("stale", current?.Custody));

    // A committed release: no current assignment from this revision on; the record keeps its former seat.
    public Task<CustodyResult> ReleaseCustodyAsync(string account, string roleClass, Subject subject, string roleId, int epoch, string holderSessionId,
        string activationId, long revision, string? hostDevice = null, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default) =>
        CustodyChange(account, roleClass, subject, roleId, epoch, holderSessionId, activationId, revision, hostDevice, authorized, ct, (now, id, current) =>
            current?.Custody is { State: CustodyState.Assigned } c && c.RoleId == id && c.Revision == revision && revision != long.MaxValue
                ? new(null, c with { State = CustodyState.Released, Revision = revision + 1 })
                : new("stale", current?.Custody));

    // What a resolver may conclude for a class-qualified subject at store time: the owning seat, a proven no-match (released or
    // never assigned), or unknown (expired without a confirmed release).
    public async Task<CustodyResult> ResolveCustodyAsync(string account, string roleClass, Subject subject,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !LaunchProtocol.IsRole(roleClass) || !Valid(subject)) { return new("bad-request"); }
        var key = CustodyKey(roleClass, subject);
        return await CustodyRun(account, (s, seats, custody, writes) =>
            !custody.TryGetValue(key, out var row) ? new(null, null, Outcome.NoMatch)
            : row.Custody.State == CustodyState.Released ? new(null, row.Custody, Outcome.NoMatch)
            : new(null, row.Custody, s.Now < row.Custody.ExpiresAt ? Outcome.Assigned : Outcome.Unknown), ct, authorized);
    }

    // One account's records, optionally one class, in a stable order; never another account's.
    public Task<CustodyResult> ListCustodyAsync(string account, string? roleClass = null, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || roleClass is not null && !LaunchProtocol.IsRole(roleClass)) { return Task.FromResult(new CustodyResult("bad-request")); }
        return CustodyRun(account, (s, seats, custody, writes) => new(null, Records: [.. custody.Values.Select(r => r.Custody)
            .Where(c => roleClass is null || c.RoleClass == roleClass)
            .OrderBy(c => c.RoleClass, StringComparer.Ordinal).ThenBy(c => Canonical(c.Subject), StringComparer.Ordinal)]), ct, authorized);
    }

    delegate CustodyResult CustodyDecision(DateTimeOffset now, string roleId, CustodyRow? current);

    Task<CustodyResult> CustodyChange(string account, string roleClass, Subject subject, string roleId, int epoch, string holderSessionId, string activationId,
        long revision, string? hostDevice, Func<CancellationToken, Task<bool>>? authorized, CancellationToken ct, CustodyDecision decide)
    {
        if (Bad(account) || !LaunchProtocol.IsRole(roleClass) || !Valid(subject) || Id(roleId) is not { } id || Id(holderSessionId) is not { } holder
            || Id(activationId) is not { } activation || epoch < 1 || revision < 0) { return Task.FromResult(new CustodyResult("bad-request")); }
        var key = CustodyKey(roleClass, subject);
        return CustodyRun(account, (s, seats, custody, writes) =>
        {
            if (s.Fence.Killed) { return new("killed"); }
            // The seat must be open, of this class, and held now (store time) by exactly the caller's binding.
            if (!seats.TryGetValue(id, out var seat) || seat.Seat.State != SeatState.Open || seat.Seat.RoleClass != roleClass) { return new("seat"); }
            if (Routing(seat.Seat, s.Now, s.Fence).Holder is not { } bound || bound.HolderEpoch != epoch || bound.HolderSessionId != holder
                || bound.ActivationId != activation || hostDevice is not null && seat.HostDevice != hostDevice) { return new("stale"); }
            custody.TryGetValue(key, out var current);
            var result = decide(s.Now, id, current);
            // Only a new record counts against the bound: a renew or release of one that does not exist stays stale.
            if (current is null && result.Error is null && custody.Count >= MaxCustody) { return new("too-many"); }
            if (result.Error is null && result.Custody is { } next)
            {
                // The seat row is rewritten unchanged under its ETag, so a holder change committed after this read fails the write.
                writes.Add(new(TableTransactionActionType.UpdateReplace, Entity(seat.Seat, seat.HostDevice), seat.ETag));
                writes.Add(current is null ? new(TableTransactionActionType.Add, CustodyEntity(key, next))
                    : new(TableTransactionActionType.UpdateReplace, CustodyEntity(key, next), current.ETag));
            }
            return result;
        }, ct, authorized);
    }

    async Task<CustodyResult> CustodyRun(string account, Func<Snapshot, IReadOnlyDictionary<string, Row>, IReadOnlyDictionary<string, CustodyRow>,
        List<TableTransactionAction>, CustodyResult> decide, CancellationToken ct, Func<CancellationToken, Task<bool>>? authorized)
    {
        var (status, result) = await fence.RunAsync(account, [Prefix, CustodyPrefix], s =>
        {
            var seats = new Dictionary<string, Row>(StringComparer.Ordinal);
            var custody = new Dictionary<string, CustodyRow>(StringComparer.Ordinal);
            try
            {
                foreach (var entity in s.Rows.Values)
                {
                    if (entity.RowKey.StartsWith(Prefix, StringComparison.Ordinal)) { var row = Read(entity); seats[row.Seat.RoleId] = row; }
                    else if (entity.RowKey.StartsWith(CustodyPrefix, StringComparison.Ordinal)) { custody[entity.RowKey] = new(ReadCustody(entity), entity.ETag); }
                }
            }
            catch (Exception e) when (e is RequestFailedException or JsonException or InvalidOperationException or FormatException)
            { return new Decision<CustodyResult>(new("unavailable"), []); }
            var writes = new List<TableTransactionAction>();
            var answer = decide(s, seats, custody, writes);
            // An expiry seen for the first time, of a custody record or of a seat binding custody checks, is committed (F's SeenAt
            // advances past it) even by a read or a refusal, so a later store response carrying an earlier time can never make the
            // same revision assigned or renewable, or the lapsed binding able to change custody, again.
            var expirySeen = custody.Values.Any(r => r.Custody.State == CustodyState.Assigned && r.Custody.ExpiresAt <= s.Now && s.Fence.SeenAt < r.Custody.ExpiresAt)
                || seats.Values.Any(r => r.Seat.Holder is { } h && h.ExpiresAt <= s.Now && s.Fence.SeenAt < h.ExpiresAt);
            return new Decision<CustodyResult>(answer, writes, writes.Count == 0 && expirySeen ? s.Fence : null);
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

    // A fixed-length key: subjects carry `/` (owner/name), which a RowKey cannot; the subject itself is stored in the row.
    static string CustodyKey(string roleClass, Subject subject) =>
        CustodyPrefix + roleClass + "~" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(subject))));

    // Only a subject its factory would build: a hand-made one (the record has a public constructor) is never committed, so a
    // stored row always reads back.
    static bool Valid(Subject? s) => s is not null && (s.Kind == "lane" ? Subject.Lane(s.Namespace!, s.Key!) : s.Kind is "pr" or "issue" && s.Number is { } n
        ? Subject.Work(s.Kind, s.Provider!, s.Repository!, n) : null) == s;

    static string Canonical(Subject s) => JsonSerializer.Serialize(new[] { s.Kind, s.Provider, s.Repository, s.Number?.ToString(System.Globalization.CultureInfo.InvariantCulture), s.Namespace, s.Key });

    static TableEntity CustodyEntity(string key, Custody c) => new("", key)
    {
        ["roleClass"] = c.RoleClass, ["subject"] = Canonical(c.Subject), ["roleId"] = c.RoleId, ["state"] = c.State.ToString(),
        ["revision"] = c.Revision, ["expiresAt"] = c.ExpiresAt,
    };

    // A row this relay cannot read fails the transaction (unavailable); it is never read as no custody.
    static Custody ReadCustody(TableEntity e)
    {
        var parts = JsonSerializer.Deserialize<string?[]>(e.GetString("subject") ?? "null");
        var subject = parts is { Length: 6 } p ? p[0] is "lane" ? Subject.Lane(p[4]!, p[5]!)
            : int.TryParse(p[3], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? Subject.Work(p[0]!, p[1]!, p[2]!, n) : null : null;
        if (subject is null || e.GetString("roleClass") is not { } roleClass || Id(e.GetString("roleId")) is not { } roleId
            || e.GetString("state") switch { "Assigned" => CustodyState.Assigned, "Released" => CustodyState.Released, _ => (CustodyState?)null } is not { } state
            || e.GetInt64("revision") is not { } revision || revision < 1
            || e.GetDateTimeOffset("expiresAt") is not { } expires || e.RowKey != CustodyKey(roleClass, subject))
        { throw new RequestFailedException("Unreadable custody row."); }
        return new(roleClass, subject, roleId, state, revision, expires);
    }
}
