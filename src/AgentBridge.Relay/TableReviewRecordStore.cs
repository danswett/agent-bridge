using System.Security.Cryptography;
using System.Text;
using Azure;
using Azure.Data.Tables;
using static AgentBridge.Relay.RoleSeatFence;

namespace AgentBridge.Relay;

// Durable review records (f-chain-native-retirement.md "Gap slices", S2; Eng ruling Dec 14): one record per (repository, pull
// request, exact head, reader family), in the relay's OWN table under an account fence F of its own. A reader claims its record
// by compare-and-swap with a lease (store time); only the live claim's holder renews, releases or writes the verdict; a verdict
// is written once, at that exact head, then the record is final. The holder is the relay-derived reader principal, never a name
// a caller supplies. A record is not a receipt: Quality's posted receipts stay the merge gate. Kill and admission are checked by
// the caller's authorized callback inside every fenced attempt. Dark: nothing reaches it until its messages are wired.
internal sealed class TableReviewRecordStore(RoleSeatFence fence)
{
    // The account kill, mirrored from the seat fence (RoleSeatBackend); this fence refuses row writes while it says killed.
    internal Task<bool> MirrorAuthorityAsync(string account, bool killed, long version, CancellationToken ct = default) =>
        Bad(account) ? Task.FromResult(false) : fence.MirrorAuthorityAsync(account, killed, version, ct);

    internal static readonly TimeSpan Lease = TimeSpan.FromMinutes(15);
    // A write reads only its own head's records: at most MaxFamilies of them. Retention (pruning old heads) is a later slice.
    internal const int MaxSummary = 4096, MaxFamilies = 8;
    const string Prefix = "R~";
    internal static readonly string[] Verdicts = ["CLEAN", "NOT CLEAN"];

    internal sealed record Key(string Repository, int Pr, string Head, string Family);

    // Holder: the live claim's principal and its lease end; Verdict, once written, makes the record final.
    // PendingHandover: a coordinator's claim (S4a, Eng ruling Dec 14), held until review-handover moves it to the reader; its
    // holder may renew or release it but never write the verdict.
    internal sealed record ReviewRecord(Key Key, long Revision, string? Holder, DateTimeOffset? LeaseEnds, string? ReaderSession, string? Model,
        string? Verdict = null, string? Summary = null, string? Writer = null, DateTimeOffset? WrittenAt = null, bool PendingHandover = false)
    {
        public bool Final => Verdict is not null;
        public bool Claimed(DateTimeOffset now) => !Final && Holder is not null && now < LeaseEnds;
    }

    internal sealed record ReviewResult(string? Error, ReviewRecord? Record = null, IReadOnlyList<ReviewRecord>? Records = null, DateTimeOffset? At = null);

    // A new claim, or the holder's renewal; another reader's live claim is held, a final record is final.
    public Task<ReviewResult> ClaimAsync(string account, Key key, string holder, string readerSession, string model,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default, bool coordinator = false)
    {
        if (Bad(account) || !Valid(key) || !Text(holder, 256) || !Text(readerSession, 128) || !Text(model, 128)) { return Refused("bad-request"); }
        return Change(account, key, authorized, ct, (now, current, head) =>
        {
            if (current?.Final == true) { return new("final", current); }
            if (current is not null && current.Claimed(now) && current.Holder != holder) { return new("held", current); }
            // The holder's renewal keeps whether it awaits handover; a new claim is a coordinator's only when it says so.
            var pending = current is not null && current.Claimed(now) && current.Holder == holder ? current.PendingHandover : coordinator;
            // Two families' reads stay independent: a reader that holds or wrote another family at this head may not take this one.
            // A coordinator claim, which can never write, is not a read: it may sit beside others, and handover checks the reader.
            if (!pending && head.Any(r => r.Key.Family != key.Family && ReadBy(r, holder, now))) { return new("conflict"); }
            return new(null, new ReviewRecord(key, (current?.Revision ?? 0) + 1, holder, now + Lease, readerSession, model, PendingHandover: pending));
        });
    }

    public Task<ReviewResult> ReleaseAsync(string account, Key key, string holder, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Valid(key) || !Text(holder, 256)) { return Refused("bad-request"); }
        return Change(account, key, authorized, ct, (now, current, _) => current is not null && current.Claimed(now) && current.Holder == holder
            ? new(null, current with { Revision = current.Revision + 1, Holder = null, LeaseEnds = null, PendingHandover = false }) : new("stale", current));
    }

    // The verdict, by the live claim's holder only, at that exact head; written once.
    public Task<ReviewResult> WriteVerdictAsync(string account, Key key, string holder, string verdict, string? summary,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Valid(key) || !Text(holder, 256) || !Verdicts.Contains(verdict) || summary is not null && !Summary(summary)) { return Refused("bad-request"); }
        return Change(account, key, authorized, ct, (now, current, _) =>
            current?.Final == true ? new("final", current)
            : current is null || !current.Claimed(now) || current.Holder != holder ? new("stale", current)
            : current.PendingHandover ? new("handover-pending", current)
            : new(null, current with { Revision = current.Revision + 1, Holder = null, LeaseEnds = null, Verdict = verdict, Summary = summary, Writer = holder, WrittenAt = now }));
    }

    // The coordinator's live claim, once, to a reader session on the same host: the lease is never extended, and afterwards only
    // the reader renews, releases or writes. The reader must not hold or have written another family at this head.
    public Task<ReviewResult> HandoverAsync(string account, Key key, string from, string to, string readerSession,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Valid(key) || !Text(from, 256) || !Text(to, 256) || !Text(readerSession, 128) || from == to
            || from.Split('/')[0] != to.Split('/')[0]) { return Refused("bad-request"); }
        return Change(account, key, authorized, ct, (now, current, head) =>
            current?.Final == true ? new("final", current)
            : current is null || !current.Claimed(now) || current.Holder != from || !current.PendingHandover ? new("stale", current)
            : head.Any(r => r.Key.Family != key.Family && ReadBy(r, to, now)) ? new("conflict")
            : new(null, current with { Revision = current.Revision + 1, Holder = to, ReaderSession = readerSession, PendingHandover = false }));
    }

    // The principal wrote this record, or holds it live as a reader (not a coordinator's claim awaiting handover).
    static bool ReadBy(ReviewRecord r, string principal, DateTimeOffset now) => r.Writer == principal || r.Claimed(now) && r.Holder == principal && !r.PendingHandover;

    // Every family's record at one exact head, in family order: what CI's review-need read (S1) consumes.
    public async Task<ReviewResult> ReadAsync(string account, string repository, int pr, string head, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Valid(new Key(repository, pr, head, "x"))) { return new("bad-request"); }
        var prefix = HeadPrefix(repository, pr, head);
        var (status, result) = await fence.RunAsync(account, [prefix], s =>
        {
            try
            {
                var records = s.Rows.Values.Select(Read).OrderBy(r => r.Key.Family, StringComparer.Ordinal).ToList();
                return new Decision<ReviewResult>(new(null, Records: records, At: s.Now), [], ExpirySeen(s, records) ? s.Fence : null);
            }
            catch (Exception e) when (e is RequestFailedException or FormatException or InvalidOperationException) { return new Decision<ReviewResult>(new("unavailable"), []); }
        }, ct, authorized);
        return Map(status, result);
    }

    // S3: GitHub webhook deliveries seen, in one partition of their own, so a replay (GitHub signs no time) is refused for
    // DeliveryWindow even across a relay restart. Null: new (and now recorded); "duplicate"; or a store error.
    internal static readonly TimeSpan DeliveryWindow = TimeSpan.FromHours(24);
    const string DeliveryPartition = "github-webhook-deliveries", DeliveryPrefix = "D~";

    public async Task<string?> SeenDeliveryAsync(string delivery, CancellationToken ct = default)
    {
        if (!Guid.TryParseExact(delivery, "D", out _)) { return "bad-request"; }
        var row = DeliveryPrefix + delivery;
        var (status, result) = await fence.RunAsync(DeliveryPartition, [DeliveryPrefix], s =>
        {
            if (s.Rows.ContainsKey(row)) { return new Decision<string?>("duplicate", []); }
            var writes = new List<TableTransactionAction> { new(TableTransactionActionType.Add, new TableEntity("", row) { ["seenAt"] = s.Now }) };
            // Deliveries past the window are deleted a few at a time; until then each one is a replay.
            writes.AddRange(s.Rows.Values.Where(e => e.GetDateTimeOffset("seenAt") is not { } at || at + DeliveryWindow <= s.Now).Take(16)
                .Select(e => new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity("", e.RowKey), e.ETag)));
            return new Decision<string?>(null, writes);
        }, ct);
        return status switch { Status.Committed or Status.ReadOnly => result, Status.Busy => "busy", Status.Unknown => "unknown", _ => "unavailable" };
    }

    // S3b: a review-needed marker for one head, from a verified webhook hint. Not a claim: it never satisfies S1 or the merge rule.
    // It expires after NeededFor; a repeat for the same head only renews it. Null: written.
    internal static readonly TimeSpan NeededFor = TimeSpan.FromHours(24);
    const string NeededPrefix = "N~";

    public async Task<string?> MarkNeededAsync(string account, string repository, int pr, string head, CancellationToken ct = default)
    {
        if (Bad(account) || !Valid(new Key(repository, pr, head, "x"))) { return "bad-request"; }
        var row = NeededPrefix + HeadPrefix(repository, pr, head)[Prefix.Length..];
        var (status, result) = await fence.RunAsync(account, [row], s =>
        {
            var entity = new TableEntity("", row) { ["repository"] = repository, ["pr"] = pr, ["head"] = head, ["expiresAt"] = s.Now + NeededFor };
            TableTransactionAction write = s.Rows.TryGetValue(row, out var current)
                ? new(TableTransactionActionType.UpdateReplace, entity, current.ETag) : new(TableTransactionActionType.Add, entity);
            return new Decision<string?>(null, [write]);
        }, ct);
        return status switch { Status.Committed => result, Status.Busy => "busy", Status.Unknown => "unknown", _ => "unavailable" };
    }

    delegate ReviewResult Decide(DateTimeOffset now, ReviewRecord? current, IReadOnlyCollection<ReviewRecord> head);

    async Task<ReviewResult> Change(string account, Key key, Func<CancellationToken, Task<bool>>? authorized, CancellationToken ct, Decide decide)
    {
        var row = RowKey(key);
        var ownerRow = OwnerRow(key.Repository, key.Pr);
        var (status, result) = await fence.RunAsync(account, [HeadPrefix(key.Repository, key.Pr, key.Head), ownerRow], s =>
        {
            var records = new Dictionary<string, (ReviewRecord Record, ETag ETag)>(StringComparer.Ordinal);
            Owner? owner;
            try
            {
                foreach (var e in s.Rows.Values.Where(e => e.RowKey != ownerRow)) { records[e.RowKey] = (Read(e), e.ETag); }
                owner = s.Rows.TryGetValue(ownerRow, out var o) ? ReadOwner(o) : null;
            }
            catch (Exception e) when (e is RequestFailedException or FormatException or InvalidOperationException) { return new Decision<ReviewResult>(new("unavailable"), []); }
            records.TryGetValue(row, out var current);
            var answer = decide(s.Now, current.Record, records.Values.Select(r => r.Record).ToList());
            if (answer.Error is not null || answer.Record is not { } next)
            { return new Decision<ReviewResult>(answer with { At = s.Now }, [], ExpirySeen(s, records.Values.Select(r => r.Record)) || OwnerExpirySeen(s, owner) ? s.Fence : null); }
            // A refusal still commits a lease it saw expire, as the decision's own refusals do.
            Decision<ReviewResult> Refuse(string error) =>
                new(new(error), [], ExpirySeen(s, records.Values.Select(r => r.Record)) || OwnerExpirySeen(s, owner) ? s.Fence : null);
            if (current.Record is null && records.Count >= MaxFamilies) { return Refuse("too-many"); }
            TableTransactionAction write = current.Record is null ? new(TableTransactionActionType.Add, Entity(row, next))
                : new(TableTransactionActionType.UpdateReplace, Entity(row, next), current.ETag);
            // S5: whoever now reads this PR (a live holder, not a coordinator's pending claim) never was its owner, and is kept as one of
            // its readers, so it can never become its owner either (the owner row, in the same transaction).
            // The verdict's writer too: the record is then final and has no holder.
            if ((next.Holder ?? (next.Final ? next.Writer : null)) is not { } reader || next.PendingHandover)
            { return new Decision<ReviewResult>(answer with { At = s.Now }, [write]); }
            if (owner?.History.Contains(reader) == true) { return Refuse("conflict"); }
            if (owner?.Readers.Contains(reader) == true) { return new Decision<ReviewResult>(answer with { At = s.Now }, [write]); }
            var known = owner ?? new Owner(key.Repository, key.Pr, null, 0, null, [], []);
            if (known.Readers.Count >= MaxReaders) { return Refuse("too-many"); }
            return new Decision<ReviewResult>(answer with { At = s.Now }, [write, OwnerWrite(ownerRow, known with { Readers = [.. known.Readers, reader] }, s.Rows.GetValueOrDefault(ownerRow))]);
        }, ct, authorized);
        return Map(status, result);
    }

    // S5a (review-records.md S5, proposal A, dark): one owner row per pull request. The owner is bound by its own session (first
    // bind wins while it is live; the holder renews or releases it, and a read-all seat holder may release it); a new holder takes a
    // new generation. History (every holder ever) and readers (every live reader ever) are kept with it, so no session is ever both.
    internal static readonly TimeSpan OwnerFor = TimeSpan.FromDays(14);
    internal const int MaxOwnerHistory = 16, MaxReaders = 32, MaxAcked = 64;
    const string OwnerPrefix = "O~";

    internal sealed record Owner(string Repository, int Pr, string? Holder, long Generation, DateTimeOffset? ExpiresAt, IReadOnlyList<string> History, IReadOnlyList<string> Readers)
    {
        public bool Bound(DateTimeOffset now) => Holder is not null && now < ExpiresAt;
        // S5b: the notices acknowledged under the current generation; a new holder's generation starts with none.
        public IReadOnlyList<string> Acked { get; init; } = [];
    }

    public sealed record OwnerResult(string? Error, Owner? Owner = null);

    // A bind reads every record of the account (records are keyed by head, not by PR) and refuses a session that holds or wrote any
    // record of this PR, so readers from before the owner row existed count too: completeness is read, never assumed. Binds are rare.
    public Task<OwnerResult> BindOwnerAsync(string account, string repository, int pr, string holder, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default) =>
        ChangeOwner(account, repository, pr, holder, authorized, ct, (now, owner, read) =>
            owner.Readers.Contains(holder) || read.Any(r => r.Key.Pr == pr && string.Equals(r.Key.Repository, repository, StringComparison.OrdinalIgnoreCase)
                && (r.Holder == holder && !r.PendingHandover || r.Writer == holder)) ? new("conflict")
            : owner.Bound(now) && owner.Holder != holder ? new("held")
            : !owner.History.Contains(holder) && owner.History.Count >= MaxOwnerHistory ? new("too-many")
            : new(null, owner with
            {
                Holder = holder, ExpiresAt = now + OwnerFor,
                Generation = owner.Bound(now) && owner.Holder == holder ? owner.Generation : owner.Generation + 1,
                Acked = owner.Bound(now) && owner.Holder == holder ? owner.Acked : [],
                History = owner.History.Contains(holder) ? owner.History : [.. owner.History, holder],
            }));

    // readAll: whether the caller holds a read-all seat (S2b-2) now; gone: whether the binding's holder is gone (Engineering's S5 ruling,
    // Dec 14). Both are asked in each attempt, after its authorization, so a read-all seat holder releases a binding it does not hold only
    // while that holder is gone: a live holder's binding is "held".
    public Task<OwnerResult> ReleaseOwnerAsync(string account, string repository, int pr, string holder, Func<bool>? readAll = null,
        Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default, Func<string, bool>? gone = null) =>
        ChangeOwner(account, repository, pr, holder, authorized, ct, (now, owner, _) =>
            !owner.Bound(now) || owner.Holder != holder && readAll?.Invoke() != true ? new("stale")
            : owner.Holder != holder && gone?.Invoke(owner.Holder!) != true ? new("held")
            : new(null, owner with { Holder = null, ExpiresAt = null }));

    async Task<OwnerResult> ChangeOwner(string account, string repository, int pr, string holder, Func<CancellationToken, Task<bool>>? authorized,
        CancellationToken ct, Func<DateTimeOffset, Owner, IReadOnlyList<ReviewRecord>, OwnerResult> decide)
    {
        if (Bad(account) || !Valid(new Key(repository, pr, new string('0', 40), "x")) || !Text(holder, 256)) { return new("bad-request"); }
        var row = OwnerRow(repository, pr);
        var (status, result) = await fence.RunAsync(account, [row, Prefix], s =>
        {
            Owner owner;
            List<ReviewRecord> read;
            try
            {
                owner = s.Rows.TryGetValue(row, out var e) ? ReadOwner(e) : new Owner(repository, pr, null, 0, null, [], []);
                read = [.. s.Rows.Values.Where(r => r.RowKey.StartsWith(Prefix, StringComparison.Ordinal)).Select(Read)];
            }
            catch (Exception e) when (e is RequestFailedException or FormatException or InvalidOperationException) { return new Decision<OwnerResult>(new("unavailable"), []); }
            var answer = decide(s.Now, owner, read);
            // A binding seen expired is committed even by a refusal, so an earlier store time can never make it live again.
            var expirySeen = OwnerExpirySeen(s, owner);
            return answer.Error is not null || answer.Owner is not { } next ? new Decision<OwnerResult>(answer, [], expirySeen ? s.Fence : null)
                : new Decision<OwnerResult>(answer, [OwnerWrite(row, next, s.Rows.GetValueOrDefault(row))]);
        }, ct, authorized);
        return status switch
        {
            Status.Committed or Status.ReadOnly => result!, Status.Busy => new("busy"), Status.NotAllowed => new("not-allowed"),
            Status.Unknown => new("unknown"), _ => new("unavailable"),
        };
    }

    // S5b (dark): an outstanding owner notice is a final NOT CLEAN record of a bound PR not yet acknowledged under the binding's current
    // generation; its opaque id names the record, its revision and that generation, so a rebind re-queues every one.
    public sealed record Notice(string Id, ReviewRecord Record, string Holder);

    static string NoticeId(ReviewRecord r, long generation) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{RowKey(r.Key)}|{r.Revision}|{generation}")))[..32];

    static IEnumerable<Notice> Outstanding(Owner o, IEnumerable<ReviewRecord> records, DateTimeOffset now) => !o.Bound(now) ? []
        : records.Where(r => r.Final && r.Verdict == "NOT CLEAN" && r.Key.Pr == o.Pr && string.Equals(r.Key.Repository, o.Repository, StringComparison.OrdinalIgnoreCase))
            .Select(r => new Notice(NoticeId(r, o.Generation), r, o.Holder!)).Where(n => !o.Acked.Contains(n.Id));

    // Every outstanding notice of the account, or only of bindings held on one device, as one consistent view (it reads every owner row
    // and record of the account: notices are rare, and records are keyed by head). Null when the store cannot answer.
    public async Task<IReadOnlyList<Notice>?> NoticesAsync(string account, string? device = null, CancellationToken ct = default)
    {
        if (Bad(account)) { return null; }
        var (status, result) = await fence.RunAsync(account, [OwnerPrefix, Prefix], s =>
        {
            try
            {
                var (owners, records) = OwnersAndRecords(s);
                return new Decision<IReadOnlyList<Notice>?>([.. owners.Values.Select(o => o.Owner)
                    .Where(o => device is null || o.Holder?.StartsWith(device + "/", StringComparison.Ordinal) == true)
                    .SelectMany(o => Outstanding(o, records, s.Now))], [], owners.Values.Any(o => OwnerExpirySeen(s, o.Owner)) ? s.Fence : null);
            }
            catch (Exception e) when (e is RequestFailedException or FormatException or InvalidOperationException) { return new Decision<IReadOnlyList<Notice>?>(null, []); }
        }, ct);
        return status is Status.Committed or Status.ReadOnly ? result : null;
    }

    // Acknowledged only by the bound device, only for a notice outstanding under the current generation: anything else is "stale".
    public async Task<string?> AckNoticeAsync(string account, string device, string notice, Func<CancellationToken, Task<bool>>? authorized = null, CancellationToken ct = default)
    {
        if (Bad(account) || !Text(device, 128) || notice is not { Length: 32 } || !notice.All(char.IsAsciiHexDigitLower)) { return "bad-request"; }
        var (status, result) = await fence.RunAsync(account, [OwnerPrefix, Prefix], s =>
        {
            try
            {
                var (owners, records) = OwnersAndRecords(s);
                foreach (var (row, (o, entity)) in owners)
                {
                    if (o.Holder?.StartsWith(device + "/", StringComparison.Ordinal) != true || !Outstanding(o, records, s.Now).Any(n => n.Id == notice)) { continue; }
                    return o.Acked.Count >= MaxAcked ? new Decision<string?>("too-many", [])
                        : new Decision<string?>(null, [OwnerWrite(row, o with { Acked = [.. o.Acked, notice] }, entity)]);
                }
                return new Decision<string?>("stale", [], owners.Values.Any(o => OwnerExpirySeen(s, o.Owner)) ? s.Fence : null);
            }
            catch (Exception e) when (e is RequestFailedException or FormatException or InvalidOperationException) { return new Decision<string?>("unavailable", []); }
        }, ct, authorized);
        return status switch { Status.Committed or Status.ReadOnly => result, Status.Busy => "busy", Status.NotAllowed => "not-allowed", Status.Unknown => "unknown", _ => "unavailable" };
    }

    static (Dictionary<string, (Owner Owner, TableEntity Entity)> Owners, List<ReviewRecord> Records) OwnersAndRecords(Snapshot s) => (
        s.Rows.Values.Where(e => e.RowKey.StartsWith(OwnerPrefix, StringComparison.Ordinal)).ToDictionary(e => e.RowKey, e => (ReadOwner(e), e), StringComparer.Ordinal),
        [.. s.Rows.Values.Where(e => e.RowKey.StartsWith(Prefix, StringComparison.Ordinal)).Select(Read)]);

    static bool OwnerExpirySeen(Snapshot s, Owner? owner) => owner?.ExpiresAt is { } ends && ends <= s.Now && s.Fence.SeenAt < ends;

    static string OwnerRow(string repository, int pr) =>
        OwnerPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{repository.ToLowerInvariant()}#{pr}")));

    static TableTransactionAction OwnerWrite(string row, Owner o, TableEntity? current)
    {
        var entity = new TableEntity("", row)
        {
            ["repository"] = o.Repository, ["pr"] = o.Pr, ["holder"] = o.Holder, ["generation"] = o.Generation, ["expiresAt"] = o.ExpiresAt,
            ["history"] = string.Join('\n', o.History), ["readers"] = string.Join('\n', o.Readers), ["acked"] = string.Join('\n', o.Acked),
        };
        return current is null ? new(TableTransactionActionType.Add, entity) : new(TableTransactionActionType.UpdateReplace, entity, current.ETag);
    }

    // An owner row this relay cannot read fails the operation, never reads as no owner.
    static Owner ReadOwner(TableEntity e)
    {
        static string[] List(string? s) => (s ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var o = new Owner(e.GetString("repository") ?? "", e.GetInt32("pr") ?? 0, e.GetString("holder"), e.GetInt64("generation") ?? -1,
            e.GetDateTimeOffset("expiresAt"), List(e.GetString("history")), List(e.GetString("readers"))) { Acked = List(e.GetString("acked")) };
        return Valid(new Key(o.Repository, o.Pr, new string('0', 40), "x")) && e.RowKey == OwnerRow(o.Repository, o.Pr) && o.Generation >= 0
            && (o.Holder is null) == (o.ExpiresAt is null) && (o.Holder is null || o.History.Contains(o.Holder))
            && o.History.Count <= MaxOwnerHistory && o.Readers.Count <= MaxReaders && o.Acked.Count <= MaxAcked && !o.History.Intersect(o.Readers).Any()
            ? o : throw new RequestFailedException("Unreadable owner row.");
    }

    // A lease seen expired for the first time is committed (F's SeenAt advances past it), even by a read or a refusal, so a later
    // store response carrying an earlier time can never make that holder live again.
    static bool ExpirySeen(Snapshot s, IEnumerable<ReviewRecord> records) =>
        records.Any(r => r.LeaseEnds is { } ends && ends <= s.Now && s.Fence.SeenAt < ends);

    static ReviewResult Map(Status status, ReviewResult? result) => status switch
    {
        Status.Committed or Status.ReadOnly => result!,
        Status.Busy => new("busy"),
        Status.NotAllowed => new("not-allowed"),
        Status.Unknown => new("unknown"),
        _ => new("unavailable"),
    };

    static Task<ReviewResult> Refused(string error) => Task.FromResult(new ReviewResult(error));

    static bool Bad(string? account) => string.IsNullOrEmpty(account);

    // owner/name as GitHub allows, a positive PR number, a full lowercase 40-hex head and a short lowercase family name.
    internal static bool Valid(Key k) => k.Repository.Split('/') is [var owner, var name] && Name(owner) && Name(name) && k.Pr > 0
        && k.Head is { Length: 40 } && k.Head.All(c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f')
        && k.Family is { Length: > 0 and <= 32 } && k.Family.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-');

    static bool Name(string s) => s.Length is > 0 and <= 100 && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    static bool Text(string? s, int max) => s is { Length: > 0 } && s.Length <= max && s.All(c => c is > ' ' and < (char)127);

    // At most 4 KB of plain text: no control characters other than line breaks and tabs.
    static bool Summary(string s) => Encoding.UTF8.GetByteCount(s) <= MaxSummary && s.All(c => !char.IsControl(c) || c is '\n' or '\r' or '\t');

    static string HeadPrefix(string repository, int pr, string head) =>
        Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{repository.ToLowerInvariant()}#{pr}@{head}"))) + "~";

    static string RowKey(Key k) => HeadPrefix(k.Repository, k.Pr, k.Head) + k.Family;

    static TableEntity Entity(string row, ReviewRecord r) => new("", row)
    {
        ["repository"] = r.Key.Repository, ["pr"] = r.Key.Pr, ["head"] = r.Key.Head, ["family"] = r.Key.Family, ["revision"] = r.Revision,
        ["holder"] = r.Holder, ["leaseEnds"] = r.LeaseEnds, ["readerSession"] = r.ReaderSession, ["model"] = r.Model,
        ["verdict"] = r.Verdict, ["summary"] = r.Summary, ["writer"] = r.Writer, ["writtenAt"] = r.WrittenAt, ["pendingHandover"] = r.PendingHandover,
    };

    // A row this relay cannot read fails the operation (unavailable); it is never read as no record.
    static ReviewRecord Read(TableEntity e)
    {
        var key = new Key(e.GetString("repository") ?? "", e.GetInt32("pr") ?? 0, e.GetString("head") ?? "", e.GetString("family") ?? "");
        var r = new ReviewRecord(key, e.GetInt64("revision") ?? 0, e.GetString("holder"), e.GetDateTimeOffset("leaseEnds"), e.GetString("readerSession"),
            e.GetString("model"), e.GetString("verdict"), e.GetString("summary"), e.GetString("writer"), e.GetDateTimeOffset("writtenAt"),
            e.GetBoolean("pendingHandover") ?? false);
        return Valid(key) && e.RowKey == RowKey(key) && r.Revision >= 1 && (r.Holder is null) == (r.LeaseEnds is null) && (!r.PendingHandover || r.Holder is not null)
            && (r.Verdict is null ? r.WrittenAt is null && r.Writer is null : Verdicts.Contains(r.Verdict) && r.WrittenAt is not null && r.Writer is not null && r.Holder is null)
            ? r : throw new RequestFailedException("Unreadable review record.");
    }
}
