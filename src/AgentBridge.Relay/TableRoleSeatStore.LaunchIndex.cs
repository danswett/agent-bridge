using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;
using static AgentBridge.Relay.RoleSeatFence;

namespace AgentBridge.Relay;

// The launch-request index (docs/design/roster-launch-request-index.md, L1; Eng grant Dec 13): rows on the seat table under the
// account fence F, in their own namespaces. A primary row `L~` is keyed by (caller scope key, target machine, request ID); the caller
// scope key is the relay's own derivation, opaque here. Only an open writes a new row (outcome starting); an update changes an
// existing, unexpired row at its current revision. A row expires 15 minutes after its durable outcome time (changedAt), which only a
// new outcome moves; observations never extend it. A journal-verified source alias gets an `A~` row in a separate namespace, never a
// fallback. Kill and the caller's admission fence every write. Dark: nothing reaches it until launchIndexV1.
internal sealed partial class TableRoleSeatStore
{
    internal const int MaxLaunchRows = 512, MaxOpensPerDevice = 64, MaxAliases = 8, PruneEach = 16;
    internal static readonly TimeSpan LaunchHorizon = TimeSpan.FromMinutes(15), ObservationLife = TimeSpan.FromSeconds(60);
    const string LaunchPrefix = "L~", AliasPrefix = "A~";
    static readonly string[] Outcomes = ["starting", "started", "unconfirmed", "failed", "refused", "busy", "unknown"];
    static readonly string[] Terminal = ["started", "failed", "refused", "busy"];

    // One request's state. Every field is from the one observation the row was last written with (observedAt, source); a field
    // null there is unknown, and the whole observation is unknown once ObservationLife has passed (a read, never a write).
    internal sealed record LaunchRow(string ScopeKey, string Machine, string RequestId, string? SourceRequestId, string Outcome, string? SessionId,
        string? ActivationId, string? Permissions, bool? Registered, long Revision, DateTimeOffset ChangedAt, DateTimeOffset ExpiresAt,
        DateTimeOffset ObservedAt, string Source, string Opener);

    // ChangedAt: the host journal's committed outcome time (review, d0a4d4db): a delayed put keeps it, never its receipt time.
    internal sealed record LaunchUpdate(string Outcome, string? SessionId = null, string? ActivationId = null, string? Permissions = null,
        bool? Registered = null, string? SourceRequestId = null, DateTimeOffset? ChangedAt = null);

    // Answer: found, none (complete for that key at Generation, never proof the request did not run), expired (unknown), ambiguous.
    // At: the store time the answer was decided at (a reader judges freshness by it, never by its own clock).
    internal sealed record LaunchResult(string? Error, LaunchRow? Row = null, string? Answer = null, long Generation = 0, IReadOnlyList<string>? Associations = null,
        DateTimeOffset? At = null);

    // Idempotent: the same open of a row still only opened answers it again; anything else that exists, expired included, is never
    // overwritten or downgraded. The opener device's unexpired rows are capped (and the account's), so no host floods the table.
    public Task<LaunchResult> OpenLaunchAsync(string account, string scopeKey, string machine, string requestId, string opener,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Scope(scopeKey) || !Machine(machine) || !Machine(opener) || Uuid(requestId) is not { } request) { return Task.FromResult(new LaunchResult("bad-request")); }
        var key = LaunchKey(scopeKey, machine, request);
        return LaunchRun(account, (s, rows, aliases, writes) =>
        {
            if (s.Fence.Killed) { return new("killed"); }
            if (rows.TryGetValue(key, out var existing))
            { return existing.Row.Revision == 1 && s.Now < existing.Row.ExpiresAt ? new(null, existing.Row, "found") : new("exists"); }
            var live = rows.Values.Where(r => s.Now < r.Row.ExpiresAt).ToList();
            if (live.Count >= MaxLaunchRows || live.Count(r => r.Row.Opener == opener) >= MaxOpensPerDevice) { return new("too-many"); }
            var row = new LaunchRow(scopeKey, machine, request, null, "starting", null, null, null, null, 1, s.Now, s.Now + LaunchHorizon, s.Now, "relay", opener);
            writes.Add(new(TableTransactionActionType.Add, LaunchEntity(key, row)));
            return new(null, row, "found");
        }, ct, authorized);
    }

    // The target host's committed journal state for an existing row, at its current revision. A terminal outcome never changes;
    // an outcome change moves changedAt (and so the expiry); the same outcome refreshes only the observation.
    public Task<LaunchResult> UpdateLaunchAsync(string account, string scopeKey, string machine, string requestId, long revision, LaunchUpdate update,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Scope(scopeKey) || !Machine(machine) || Uuid(requestId) is not { } request || revision < 1 || !Valid(update))
        { return Task.FromResult(new LaunchResult("bad-request")); }
        var key = LaunchKey(scopeKey, machine, request);
        return LaunchRun(account, (s, rows, aliases, writes) =>
        {
            if (s.Fence.Killed) { return new("killed"); }
            if (!rows.TryGetValue(key, out var current)) { return new("no-row"); }
            var row = current.Row;
            if (s.Now >= row.ExpiresAt) { return new("expired"); }
            if (revision != row.Revision || revision == long.MaxValue) { return new("stale", row); }
            // A terminal outcome never changes, and nothing goes back to starting.
            if (Terminal.Contains(row.Outcome) && update.Outcome != row.Outcome || update.Outcome == "starting" && row.Outcome != "starting") { return new("conflict", row); }
            var source = update.SourceRequestId is { } given ? Uuid(given) : null;
            if (row.SourceRequestId is not null && source != row.SourceRequestId) { return new("conflict", row); }
            var changed = update.Outcome != row.Outcome;
            // The journal's outcome time, kept within (the row's last outcome time, store time]: never later than now, never earlier.
            var at = update.ChangedAt is { } c ? (c > s.Now ? s.Now : c < row.ChangedAt ? row.ChangedAt : c) : s.Now;
            var next = row with
            {
                SourceRequestId = source, Outcome = update.Outcome, SessionId = Uuid(update.SessionId), ActivationId = Activation(update.ActivationId),
                Permissions = update.Permissions, Registered = update.Registered, Revision = row.Revision + 1,
                ChangedAt = changed ? at : row.ChangedAt, ExpiresAt = changed ? at + LaunchHorizon : row.ExpiresAt, ObservedAt = s.Now, Source = "host",
            };
            writes.Add(new(TableTransactionActionType.UpdateReplace, LaunchEntity(key, next), current.ETag));
            if (source is not null && row.SourceRequestId is null)
            {
                var prefix = AliasKey(scopeKey, machine, source);
                if (aliases.Keys.Count(k => k.StartsWith(prefix, StringComparison.Ordinal)) >= MaxAliases) { return new("too-many", row); }
                writes.Add(new(TableTransactionActionType.Add, new TableEntity("", prefix + request) { ["launch"] = key }));
            }
            return new(null, next, "found");
        }, ct, authorized);
    }

    // The exact primary key only. A wrong scope, machine or request is a different key: it answers exactly as no row.
    public Task<LaunchResult> GetLaunchAsync(string account, string scopeKey, string machine, string requestId,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Scope(scopeKey) || !Machine(machine) || Uuid(requestId) is not { } request) { return Task.FromResult(new LaunchResult("bad-request")); }
        var key = LaunchKey(scopeKey, machine, request);
        return LaunchRun(account, (s, rows, aliases, writes) => Answer(s, rows.TryGetValue(key, out var r) ? r.Row : null), ct, authorized);
    }

    // The alias namespace: the canonical requests verified for a source request ID. One association with an unexpired row resolves
    // to it; several are ambiguous (the caller needs its exact primary key); none is a complete none for that alias key.
    public Task<LaunchResult> GetLaunchAliasAsync(string account, string scopeKey, string machine, string sourceRequestId,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Scope(scopeKey) || !Machine(machine) || Uuid(sourceRequestId) is not { } source) { return Task.FromResult(new LaunchResult("bad-request")); }
        var prefix = AliasKey(scopeKey, machine, source);
        return LaunchRun(account, (s, rows, aliases, writes) =>
        {
            var found = aliases.Where(a => a.Key.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(a => a.Key, StringComparer.Ordinal).ToList();
            var requests = found.Select(a => a.Key[prefix.Length..]).ToList();
            if (found.Count > 1) { return new(null, Answer: "ambiguous", Generation: s.Fence.Generation, Associations: requests, At: s.Now); }
            var answer = Answer(s, found.Count == 1 && rows.TryGetValue(found[0].Value, out var r) ? r.Row : null);
            return answer with { Associations = requests, Answer = found.Count == 1 && answer.Answer == "none" ? "unknown" : answer.Answer };
        }, ct, authorized);
    }

    static LaunchResult Answer(Snapshot s, LaunchRow? row) => row is null ? new(null, Answer: "none", Generation: s.Fence.Generation, At: s.Now)
        : new(null, row, s.Now < row.ExpiresAt ? "found" : "expired", s.Fence.Generation, At: s.Now);

    delegate LaunchResult LaunchDecision(Snapshot s, IReadOnlyDictionary<string, (LaunchRow Row, ETag ETag)> rows, IReadOnlyDictionary<string, string> aliases,
        List<TableTransactionAction> writes);

    async Task<LaunchResult> LaunchRun(string account, LaunchDecision decide, CancellationToken ct, Func<CancellationToken, Task<bool>>? authorized)
    {
        var (status, result) = await fence.RunAsync(account, [LaunchPrefix, AliasPrefix], s =>
        {
            var rows = new Dictionary<string, (LaunchRow, ETag)>(StringComparer.Ordinal);
            var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
            var etags = new Dictionary<string, ETag>(StringComparer.Ordinal);
            try
            {
                foreach (var e in s.Rows.Values)
                {
                    if (e.RowKey.StartsWith(LaunchPrefix, StringComparison.Ordinal)) { rows[e.RowKey] = (ReadLaunch(e), e.ETag); }
                    else if (e.RowKey.StartsWith(AliasPrefix, StringComparison.Ordinal))
                    { aliases[e.RowKey] = e.GetString("launch") is { } k && k.StartsWith(LaunchPrefix, StringComparison.Ordinal) ? k : throw Unreadable(); etags[e.RowKey] = e.ETag; }
                }
            }
            catch (Exception e) when (e is RequestFailedException or InvalidOperationException or FormatException)
            { return new Decision<LaunchResult>(new("unavailable"), []); }
            var writes = new List<TableTransactionAction>();
            var answer = decide(s, rows, aliases, writes);
            // A write also removes a few long-expired rows, and the alias rows that point at them, so the account never fills up.
            if (answer.Error is null && writes.Count > 0)
            {
                var gone = rows.Where(r => s.Now >= r.Value.Item1.ExpiresAt + LaunchHorizon).Take(PruneEach).Select(r => r.Key).ToHashSet(StringComparer.Ordinal);
                writes.AddRange(gone.Select(k => new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity("", k), rows[k].Item2)));
                writes.AddRange(aliases.Where(a => gone.Contains(a.Value)).Select(a => new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity("", a.Key), etags[a.Key])));
            }
            // An expiry seen for the first time is committed (F's SeenAt advances past it), even by a read, so a later store response
            // carrying an earlier time can never make the row current again.
            var expirySeen = rows.Values.Any(r => r.Item1.ExpiresAt <= s.Now && s.Fence.SeenAt < r.Item1.ExpiresAt);
            var commit = answer.Error is null ? writes : [];
            return new Decision<LaunchResult>(answer, commit, commit.Count == 0 && expirySeen ? s.Fence : null);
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

    static bool Valid(LaunchUpdate u) => Outcomes.Contains(u.Outcome)
        && (u.SessionId is null || Uuid(u.SessionId) is not null) && (u.ActivationId is null || Activation(u.ActivationId) is not null)
        && (u.SourceRequestId is null || Uuid(u.SourceRequestId) is not null) && u.Permissions is null or "ask" or "allowAll"
        // Registered needs both execution IDs; started alone never proves it.
        && (u.Registered != true || u.SessionId is not null && u.ActivationId is not null);

    // The host's activation ID (FleetActivations, as the registry publishes it): 32 lowercase hex.
    static string? Activation(string? text) => text is { Length: 32 } && text.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f') ? text : null;

    static bool Scope(string? key) => key is { Length: 64 } && key.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    static bool Machine(string? id) => id is { Length: 32 } && id.All(char.IsAsciiHexDigit);

    // A canonical lowercase UUID only: anything else is not a lookup miss but a bad request.
    static string? Uuid(string? text) => text is not null && Guid.TryParseExact(text, "D", out var g) && g.ToString("D") == text ? text : null;

    static string Hash(params string[] parts) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', parts))));

    static string LaunchKey(string scope, string machine, string request) => LaunchPrefix + Hash(scope, machine, request);

    static string AliasKey(string scope, string machine, string source) => AliasPrefix + Hash(scope, machine, source) + "~";

    static TableEntity LaunchEntity(string key, LaunchRow r) => new("", key)
    {
        ["scope"] = r.ScopeKey, ["machine"] = r.Machine, ["request"] = r.RequestId, ["source"] = r.SourceRequestId, ["outcome"] = r.Outcome,
        ["session"] = r.SessionId, ["activation"] = r.ActivationId, ["permissions"] = r.Permissions, ["registered"] = r.Registered,
        ["revision"] = r.Revision, ["changedAt"] = r.ChangedAt, ["expiresAt"] = r.ExpiresAt, ["observedAt"] = r.ObservedAt, ["by"] = r.Source, ["opener"] = r.Opener,
    };

    // A row this relay cannot read fails the read (unavailable); it is never read as no request.
    static LaunchRow ReadLaunch(TableEntity e)
    {
        var row = new LaunchRow(e.GetString("scope") ?? "", e.GetString("machine") ?? "", e.GetString("request") ?? "", e.GetString("source"),
            e.GetString("outcome") ?? "", e.GetString("session"), e.GetString("activation"), e.GetString("permissions"), e.GetBoolean("registered"),
            e.GetInt64("revision") ?? 0, e.GetDateTimeOffset("changedAt") ?? default, e.GetDateTimeOffset("expiresAt") ?? default,
            e.GetDateTimeOffset("observedAt") ?? default, e.GetString("by") ?? "", e.GetString("opener") ?? "");
        // A stored row meets every rule a write does (registered needs both execution IDs), else it fails closed as unreadable.
        return Scope(row.ScopeKey) && Machine(row.Machine) && Machine(row.Opener) && Uuid(row.RequestId) is not null && row.Revision >= 1
            && Valid(new LaunchUpdate(row.Outcome, row.SessionId, row.ActivationId, row.Permissions, row.Registered, row.SourceRequestId))
            && row.Source is "relay" or "host" && e.RowKey == LaunchKey(row.ScopeKey, row.Machine, row.RequestId) && row.ExpiresAt == row.ChangedAt + LaunchHorizon
            ? row : throw Unreadable();
    }

    static RequestFailedException Unreadable() => new("Unreadable launch row.");
}
