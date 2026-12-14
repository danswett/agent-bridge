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
    // A write reads only its own head's records: at most MaxFamilies of them. Old heads go by PruneAsync (retention).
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

    // Retention (review-records.md "Retention"): a record goes RecordRetention after its verdict, or, with none, after its last change
    // (a live claim renews that); a review-needed marker once it has expired. One pass deletes at most PruneBatch rows, in one
    // fenced transaction with F, each bound to the ETag it was read at, so a racing write wins and the row waits for a later pass.
    // A head whose records are pruned reads as needed again: retention never makes a read look done. Returns the rows deleted.
    internal static readonly TimeSpan RecordRetention = TimeSpan.FromDays(30);
    internal const int PruneBatch = 64;

    public async Task<int?> PruneAsync(string account, CancellationToken ct = default)
    {
        if (Bad(account)) { return null; }
        var (status, result) = await fence.RunAsync(account, [Prefix, NeededPrefix], s =>
        {
            var old = s.Rows.Values.Where(e => Expired(e, s.Now)).Take(PruneBatch)
                .Select(e => new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity("", e.RowKey), e.ETag)).ToList();
            return new Decision<int>(old.Count, old);
        }, ct);
        return status is Status.Committed or Status.ReadOnly ? result : null;
    }

    // A row with no time it can be aged by (unreadable as a record) is kept: retention never deletes what it cannot read.
    static bool Expired(TableEntity e, DateTimeOffset now) => e.RowKey.StartsWith(NeededPrefix, StringComparison.Ordinal)
        ? e.GetDateTimeOffset("expiresAt") is { } expires && expires <= now
        : (e.GetDateTimeOffset("writtenAt") ?? e.GetDateTimeOffset("changedAt")) is { } at && at + RecordRetention <= now
            && (e.GetDateTimeOffset("leaseEnds") is not { } lease || lease <= now);

    // At most one pass per account per PruneEvery on this relay, started by the webhook path; nothing else waits on it.
    internal static readonly TimeSpan PruneEvery = TimeSpan.FromHours(1);
    readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> pruned = new(StringComparer.Ordinal);

    public bool PruneDue(string account, long nowMs)
    {
        var last = pruned.GetOrAdd(account, long.MinValue);
        return (last == long.MinValue || nowMs - last >= (long)PruneEvery.TotalMilliseconds) && pruned.TryUpdate(account, nowMs, last);
    }

    delegate ReviewResult Decide(DateTimeOffset now, ReviewRecord? current, IReadOnlyCollection<ReviewRecord> head);

    async Task<ReviewResult> Change(string account, Key key, Func<CancellationToken, Task<bool>>? authorized, CancellationToken ct, Decide decide)
    {
        var row = RowKey(key);
        var (status, result) = await fence.RunAsync(account, [HeadPrefix(key.Repository, key.Pr, key.Head)], s =>
        {
            var records = new Dictionary<string, (ReviewRecord Record, ETag ETag)>(StringComparer.Ordinal);
            try { foreach (var e in s.Rows.Values) { records[e.RowKey] = (Read(e), e.ETag); } }
            catch (Exception e) when (e is RequestFailedException or FormatException or InvalidOperationException) { return new Decision<ReviewResult>(new("unavailable"), []); }
            records.TryGetValue(row, out var current);
            var answer = decide(s.Now, current.Record, records.Values.Select(r => r.Record).ToList());
            if (answer.Error is not null || answer.Record is not { } next)
            { return new Decision<ReviewResult>(answer with { At = s.Now }, [], ExpirySeen(s, records.Values.Select(r => r.Record)) ? s.Fence : null); }
            if (current.Record is null && records.Count >= MaxFamilies) { return new Decision<ReviewResult>(new("too-many"), []); }
            TableTransactionAction write = current.Record is null ? new(TableTransactionActionType.Add, Entity(row, next, s.Now))
                : new(TableTransactionActionType.UpdateReplace, Entity(row, next, s.Now), current.ETag);
            return new Decision<ReviewResult>(answer with { At = s.Now }, [write]);
        }, ct, authorized);
        return Map(status, result);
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

    // changedAt: the store's time of the record's last change, which retention counts a record without a verdict from.
    static TableEntity Entity(string row, ReviewRecord r, DateTimeOffset now) => new("", row)
    {
        ["changedAt"] = now,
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
