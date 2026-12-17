using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Transport;
using Azure;
using Azure.Identity;

namespace AgentBridge.Relay;

public sealed class RelayQueueException(string code) : Exception("Relay message queue: " + code)
{
    public string Code => code;
}

// Storage foundation: callers must authenticate admission and durable host acknowledgements.
// Defaults-off message ingress owns custody; no background delivery worker is activated.
// One account document makes cross-mailbox admission atomic, including on different replicas.
// Request bindings consume document space after receipt retention expires, until requestBindingLifetime deletes them (#7847).
public sealed partial class RelayMessageQueue(IRosterStore store, ILogger<RelayMessageQueue> log,
    TimeProvider? time = null, TimeSpan? messageTtl = null, RelayMessageBounds? bounds = null,
    TimeSpan? receiptRetention = null, TimeSpan? requestBindingLifetime = null)
{
    public const int MaxDocumentBytes = 192 * 1024, MaxMessages = 1024, MaxCapsuleBytes = 16 * 1024;
    public const string Queued = "queued", DeliveredToHost = "delivered-to-host";
    const int FencedVersion = 3;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    public sealed record Offer(Guid Request, string SenderHost, string Principal, string Session, byte[] Capsule);
    public sealed record Receipt(Guid Request, string State, string? Reason = null)
    {
        // O3: sticky history that the session handoff may have typed, and a target host's outcome after expiry.
        public bool Uncertain { get; init; }
        public string? Late { get; init; }
    }
    public sealed record Delivery(Offer Message, DateTimeOffset AcceptedAt);
    sealed record Entry(Guid Request, string TargetHost, string SenderHost, string Principal, string Session,
        string Digest, byte[]? Capsule, DateTimeOffset AcceptedAt, string State, DateTimeOffset? TerminalAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RelayMessageEvidence? Evidence = null)
    {
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? Uncertain { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DateTimeOffset? OutcomeAt { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Late { get; init; }
    }
    sealed record Document(int Version, List<Entry> Entries);

    public Task<Receipt> AcceptAsync(string account, string host, Offer offer, CancellationToken ct = default) =>
        AcceptAsync(account, host, offer, null, ct);

    // Evidence is written with the capsule or not at all. A replay keeps the first admission's evidence.
    public Task<Receipt> AcceptAsync(string account, string host, Offer offer, RelayMessageEvidence? evidence,
        CancellationToken ct = default)
    {
        offer = Valid(offer);
        if (evidence is not null)
        {
            evidence = evidence with { Device = evidence.Device?.ToLowerInvariant()! };
            if (!Binds(evidence, offer.SenderHost) || evidence.Account != account)
            { throw new ArgumentException("Invalid relay message evidence.", nameof(evidence)); }
        }
        var capsule = offer.Capsule.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(capsule));
        return ChangeAsync(account, host, entries =>
        {
            var target = entries.Where(e => e.TargetHost == host.ToLowerInvariant()).ToList();
            if (target.Find(e => e.Request == offer.Request) is { } prior)
            {
                if (Conflicts(prior, offer, digest)) { throw new RelayQueueException("request-conflict"); }
                return (ReceiptFor(prior), false);
            }
            if (target.Count >= MaxMessages) { throw new RelayQueueException("queue-bound"); }
            CheckAdmissionBounds(target, offer);
            CheckAccountBounds(entries, offer);
            entries.Add(new(offer.Request, host.ToLowerInvariant(), offer.SenderHost, offer.Principal, offer.Session,
                digest, capsule, clock.GetUtcNow(), Queued, Evidence: evidence));
            return (new Receipt(offer.Request, Queued), true);
        }, ct, admission: true);
    }

    // Looks up a named put's committed entry (the same mailbox read as LookupAsync), so a retry the roster no longer
    // lists returns its receipt (or request-conflict, or migration-required) instead of being refused or rerouted.
    public Task<Receipt?> BoundAsync(string account, string host, Offer offer, CancellationToken ct = default)
    {
        offer = Valid(offer);
        var digest = Convert.ToHexString(SHA256.HashData(offer.Capsule));
        return RunAsync<Receipt?>(async token =>
        {
            var (_, document) = await ReadMailboxAsync(account, host, token);
            return document.Entries.Find(e => e.TargetHost == host.ToLowerInvariant() && e.Request == offer.Request) is not { } prior ? null :
                Conflicts(prior, offer, digest) ? throw new RelayQueueException("request-conflict") : ReceiptFor(prior);
        }, ct);
    }

    static Offer Valid(Offer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (offer.Request == Guid.Empty || !Wire.IsDeviceId(offer.SenderHost) ||
            !Text(offer.Principal) || !Text(offer.Session) || offer.Capsule is not { Length: > 0 and <= MaxCapsuleBytes })
        { throw new ArgumentException("Invalid relay message offer.", nameof(offer)); }
        return offer with { SenderHost = offer.SenderHost.ToLowerInvariant() };
    }

    static bool Conflicts(Entry prior, Offer offer, string digest) => prior.SenderHost != offer.SenderHost ||
        prior.Principal != offer.Principal || prior.Session != offer.Session || prior.Digest != digest;

    // At most the oldest unacknowledged offer of each session; a reconnect reads the same heads.
    public Task<IReadOnlyList<Delivery>> PendingAsync(string account, string host, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            var (_, document) = await ReadMailboxAsync(account, host, token);
            return (IReadOnlyList<Delivery>)document.Entries.Where(e => e.TargetHost == host.ToLowerInvariant() && e.State == Queued)
                .DistinctBy(e => e.Session).Select(e => new Delivery(
                    new(e.Request, e.SenderHost, e.Principal, e.Session, e.Capsule!.ToArray()), e.AcceptedAt)).ToArray();
        }, ct);

    internal bool IsExpired(Delivery delivery) => IsExpired(delivery.AcceptedAt, clock.GetUtcNow());

    // The host argument must be the acknowledging socket's authenticated device, not message input.
    public Task<Receipt> AcknowledgeAsync(string account, string host, Guid request, CancellationToken ct = default) =>
        AcknowledgeAsync(account, host, request, null, ct);

    public Task<Receipt> AcknowledgeAsync(string account, string host, Guid request, string? session, CancellationToken ct = default) =>
        ChangeAsync(account, host, entries =>
        {
            var index = entries.FindIndex(e => e.TargetHost == host.ToLowerInvariant() && e.Request == request);
            if (index < 0) { throw new RelayQueueException("not-found"); }
            var entry = entries[index];
            if (session is not null && entry.Session != session) { throw new RelayQueueException("request-conflict"); }
            if (entry.State != Queued) { return (ReceiptFor(entry), false); }
            // Preserve the digest and binding after retirement so an old UUID cannot acquire new text.
            entries[index] = entry with { Capsule = null, State = DeliveredToHost, TerminalAt = clock.GetUtcNow() };
            return (new Receipt(request, DeliveredToHost), true);
        }, ct);

    public Task<Receipt?> LookupAsync(string account, string host, string senderHost, string principal,
        Guid request, CancellationToken ct = default) => RunAsync(async token =>
        {
            var (_, document) = await ReadMailboxAsync(account, host, token);
            var entry = document.Entries.Find(e => e.TargetHost == host.ToLowerInvariant() && e.Request == request &&
                string.Equals(e.SenderHost, senderHost, StringComparison.OrdinalIgnoreCase) && e.Principal == principal);
            return entry is null ? null : ReceiptFor(entry);
        }, ct);

    // Called on host reconnect by a future wire adapter. True must mean an authenticated host
    // confirmed its durable lane write, never that a socket send completed or an item is pending.
    public async Task<int> ForwardAsync(string account, string host,
        Func<Delivery, CancellationToken, Task<bool>> durableLaneWrite, CancellationToken ct = default)
    {
        var attempted = new HashSet<Guid>();
        var confirmed = 0;
        while (true)
        {
            var heads = (await PendingAsync(account, host, ct)).Where(d => attempted.Add(d.Message.Request)).ToArray();
            if (heads.Length == 0) { return confirmed; }
            foreach (var delivery in heads)
            {
                ct.ThrowIfCancellationRequested();
                if (IsExpired(delivery)) { continue; }
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                try
                {
                    if (!await durableLaneWrite(delivery, linked.Token).WaitAsync(linked.Token)) { continue; }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                { log.LogWarning("Relay queue host confirmation timed out"); continue; }
                if ((await AcknowledgeAsync(account, host, delivery.Message.Request, ct)).State == DeliveredToHost)
                { confirmed++; }
            }
        }
    }

    Task<Receipt> ChangeAsync(string account, string host, Func<List<Entry>, (Receipt Receipt, bool Changed)> change,
        CancellationToken ct, bool admission = false) => RunAsync(async token =>
        {
            var name = Name(account, host);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var (stored, document) = await ReadMailboxAsync(account, host, token);
                var result = change(document.Entries);
                if (!result.Changed) { return result.Receipt; }
                // The previous relay's entry has no Evidence member, so any rewrite it made would silently drop
                // evidence. It reads only version 2: a document holding evidence is written, and stays, version 3,
                // so an old replica's in-flight write misses its ETag and its retry or a rollback fails closed.
                if (document.Entries.Any(e => e.Evidence is not null)) { document = document with { Version = Math.Max(document.Version, FencedVersion) }; }
                // Outcome fields, and an admission's outcome reserve, fence the same way one version on (O3): a version 2 or 3
                // replica cannot read the document, so can neither drop the fields nor admit into the reserved room.
                if (admission || document.Entries.Any(e => e.OutcomeAt is not null)) { document = document with { Version = OutcomeVersion }; }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(document);
                // Reserve 31 bytes for null becoming a maximum-length JSON terminal timestamp.
                var retirementBytes = document.Entries.Where(e => e.State == Queued).Sum(e =>
                    Math.Max(0, 31 + DeliveredToHost.Length - Queued.Length + 2 - 4 * ((e.Capsule!.Length + 2) / 3)));
                // Admission also keeps room for each entry's session outcome still to come, so a report is never refused
                // for space. Only admission: a document from before S9 reserved none, and its acks must still commit.
                if (admission) { retirementBytes += document.Entries.Sum(OutcomeRoom); }
                if (bytes.Length + retirementBytes > MaxDocumentBytes) { throw new RelayQueueException("queue-bound"); }
                if (await store.WriteAsync(name, bytes, stored?.ETag, token) is not null) { return result.Receipt; }
            }
            throw new RelayQueueException("unavailable");
        }, ct);

    async Task<(StoredRoster? Stored, Document Document)> ReadDocumentAsync(string name, string account, CancellationToken ct)
    {
        var stored = await store.ReadAsync(name, ct);
        if (stored is null) { return (null, new(2, [])); }
        if (stored.Body.Length is 0 or > MaxDocumentBytes) { throw new InvalidDataException(); }
        var document = JsonSerializer.Deserialize<Document>(stored.Body);
        if (document is not { Version: 2 or FencedVersion or OutcomeVersion, Entries: not null } ||
            (document.Version != OutcomeVersion && document.Entries.Any(e => e is not null && (e.Uncertain is not null || e.OutcomeAt is not null || e.Late is not null))) ||
            document.Entries.GroupBy(e => e?.TargetHost).Any(g => g.Count() > MaxMessages) ||
            // Evidence the previous relay could have rewritten was never fenced, so it is not custody.
            (document.Version == 2 && document.Entries.Any(e => e?.Evidence is not null)))
        { throw new InvalidDataException(); }
        var ids = new HashSet<(string, Guid)>();
        foreach (var e in document.Entries)
        {
            if (e is null || !Wire.IsDeviceId(e.TargetHost) || e.TargetHost != e.TargetHost.ToLowerInvariant() ||
                e.Request == Guid.Empty || !ids.Add((e.TargetHost, e.Request)) || !Wire.IsDeviceId(e.SenderHost) ||
                !Text(e.Principal) || !Text(e.Session) || e.Digest is not { Length: 64 } ||
                e.State is not (Queued or DeliveredToHost or FailedExpired or ExpiredRetention or DeliveredToSession or FailedTargetEnded or FailedRefused) ||
                (e.State is Queued or ExpiredRetention ? e.TerminalAt is not null : e.TerminalAt is null) || !ValidOutcome(e) ||
                (e.State == Queued ? e.Capsule is not { Length: > 0 and <= MaxCapsuleBytes } ||
                    Convert.ToHexString(SHA256.HashData(e.Capsule)) != e.Digest : e.Capsule is not null) ||
                // Evidence is bound to the account whose document holds it; a moved entry is not custody. This
                // is checked here so a foreign entry fails closed before expiry or retention rewrites anything.
                (e.Evidence is not null && (!Binds(e.Evidence, e.SenderHost) || e.Evidence.Account != account)))
            { throw new InvalidDataException(); }
        }
        return (stored, document);
    }

    async Task<(StoredRoster? Stored, Document Document)> ReadMailboxAsync(string account, string host, CancellationToken ct)
    {
        var name = Name(account, host);
        // Never mistake an earlier inert mailbox's accepted custody for an unknown request.
        var legacy = "messages/v1/" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(account + "\n" + host.ToLowerInvariant())));
        if (await store.ReadAsync(legacy, ct) is not null) { throw new RelayQueueException("migration-required"); }
        return await ReadAsync(name, account, ct);
    }

    async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            timeout.Token.ThrowIfCancellationRequested();
            return await operation(timeout.Token);
        }
        catch (RelayQueueException e) { log.LogWarning("Relay queue operation refused: {Code}", e.Code); throw; }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or InvalidDataException or JsonException or RequestFailedException
            or AuthenticationFailedException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            log.LogWarning("Relay queue storage unavailable");
            throw new RelayQueueException("unavailable");
        }
    }

    static bool Text(string? text) => !string.IsNullOrWhiteSpace(text) && text.Length <= 256;
    static bool Binds(RelayMessageEvidence evidence, string senderHost) =>
        evidence.Profile == RelayMessageEvidence.HostSocketRoster && evidence.Device == senderHost;
    static string Name(string account, string host)
    {
        if (account is not { Length: > 0 and <= 20 } || account.Any(c => c is < '0' or > '9') || !Wire.IsDeviceId(host))
        { throw new ArgumentException("Invalid relay message mailbox."); }
        return "messages/v2/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)));
    }
}
