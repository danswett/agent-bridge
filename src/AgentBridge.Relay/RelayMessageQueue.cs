using System.Runtime.CompilerServices;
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
// Permanent request bindings still consume document space after receipt retention expires.
public sealed partial class RelayMessageQueue(IRosterStore store, ILogger<RelayMessageQueue> log,
    TimeProvider? time = null, TimeSpan? messageTtl = null, RelayMessageBounds? bounds = null,
    TimeSpan? receiptRetention = null)
{
    public const int MaxDocumentBytes = 192 * 1024, MaxMessages = 1024, MaxCapsuleBytes = 16 * 1024;
    public const string Queued = "queued", DeliveredToHost = "delivered-to-host";
    const int FencedVersion = 3, HostlessVersion = 4;
    readonly TimeProvider clock = time ?? TimeProvider.System;
    public sealed record Offer(Guid Request, string SenderHost, string Principal, string Session, byte[] Capsule);
    public sealed record Receipt(Guid Request, string State, string? Reason = null);
    public sealed record Delivery(Offer Message, DateTimeOffset AcceptedAt);
    sealed record Entry(Guid Request, string TargetHost, string SenderHost, string Principal, string Session,
        string Digest, byte[]? Capsule, DateTimeOffset AcceptedAt, string State, DateTimeOffset? TerminalAt = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] RelayMessageEvidence? Evidence = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Hostless = false);
    sealed record Document(int Version, List<Entry> Entries);

    public Task<Receipt> AcceptAsync(string account, string host, Offer offer, CancellationToken ct = default) =>
        AcceptAsync(account, host, offer, null, ct);

    // Evidence is written with the capsule or not at all. A replay keeps the first admission's evidence.
    public Task<Receipt> AcceptAsync(string account, string host, Offer offer, RelayMessageEvidence? evidence,
        CancellationToken ct = default) => AcceptCore(account, host, offer, evidence, null, ct);

    // A host-less put binds its request to the first host that accepted it, atomically with acceptance, so a retry
    // after the session moves returns that host's receipt rather than queueing the request in a second mailbox.
    public async Task<(string Host, Receipt Receipt)> AcceptHostlessAsync(string account, string host, Offer offer,
        CancellationToken ct = default)
    {
        var bound = new StrongBox<string>();
        var receipt = await AcceptCore(account, host, offer, null, bound, ct);
        return (bound.Value!, receipt);
    }

    // Read-only: the host and receipt a host-less request (or, given a host, its entry by request id) is already
    // bound to, so a retry the roster can't resolve returns its receipt, request-conflict or migration-required.
    public Task<(string Host, Receipt Receipt)?> BoundAsync(string account, Offer offer, CancellationToken ct = default,
        string? host = null)
    {
        var (bind, _, digest) = Prepare(offer);
        return RunAsync<(string Host, Receipt Receipt)?>(async token =>
        {
            var (_, document) = await ReadAsync(Name(account), account, token);
            if (document.Entries.Find(e => host is null ? Binds(e, bind) :
                e.TargetHost == host.ToLowerInvariant() && e.Request == bind.Request) is not { } e)
            { if (host is not null) { await CheckLegacyAsync(account, host, token); } return null; }
            if (e.Digest != digest || !Binds(e, bind, host)) { throw new RelayQueueException("request-conflict"); }
            await CheckLegacyAsync(account, e.TargetHost, token);
            return (e.TargetHost, ReceiptFor(e));
        }, ct);
    }

    static (Offer Offer, byte[] Capsule, string Digest) Prepare(Offer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (offer.Request == Guid.Empty || !Wire.IsDeviceId(offer.SenderHost) ||
            !Text(offer.Principal) || !Text(offer.Session) || offer.Capsule is not { Length: > 0 and <= MaxCapsuleBytes })
        { throw new ArgumentException("Invalid relay message offer.", nameof(offer)); }
        var capsule = offer.Capsule.ToArray();
        return (offer with { SenderHost = offer.SenderHost.ToLowerInvariant() }, capsule,
            Convert.ToHexString(SHA256.HashData(capsule)));
    }

    Task<Receipt> AcceptCore(string account, string host, Offer offer, RelayMessageEvidence? evidence,
        StrongBox<string>? bound, CancellationToken ct)
    {
        (offer, var capsule, var digest) = Prepare(offer);
        if (evidence is not null)
        {
            evidence = evidence with { Device = evidence.Device?.ToLowerInvariant()! };
            if (!Binds(evidence, offer.SenderHost) || evidence.Account != account)
            { throw new ArgumentException("Invalid relay message evidence.", nameof(evidence)); }
        }
        string Route(List<Entry> entries) => (bound is null ? null : entries.Find(e => Binds(e, offer))?.TargetHost) ??
            host.ToLowerInvariant();
        return ChangeAsync(account, host, entries =>
        {
            var mailbox = Route(entries);
            if (bound is not null) { bound.Value = mailbox; }
            var target = entries.Where(e => e.TargetHost == mailbox).ToList();
            if (target.Find(e => e.Request == offer.Request) is { } prior)
            {
                if (prior.SenderHost != offer.SenderHost || prior.Principal != offer.Principal ||
                    prior.Session != offer.Session || prior.Digest != digest)
                { throw new RelayQueueException("request-conflict"); }
                if (bound is null || prior.Hostless) { return (ReceiptFor(prior), false); }
                // A named entry a host-less put lands on becomes its explicit binding, so later retries stay here.
                entries[entries.IndexOf(prior)] = prior with { Hostless = true };
                return (ReceiptFor(prior), true);
            }
            if (target.Count >= MaxMessages) { throw new RelayQueueException("queue-bound"); }
            CheckAdmissionBounds(target, offer);
            CheckAccountBounds(entries, offer);
            entries.Add(new(offer.Request, mailbox, offer.SenderHost, offer.Principal, offer.Session,
                digest, capsule, clock.GetUtcNow(), Queued, Evidence: evidence, Hostless: bound is not null));
            return (new Receipt(offer.Request, Queued), true);
        }, ct, bound is null ? null : Route);
    }

    // Only an explicit host-less binding counts: named puts may reuse one request id across several mailboxes.
    static bool Binds(Entry e, Offer offer, string? host = null) =>
        (host is null ? e.Hostless : e.TargetHost == host.ToLowerInvariant()) && e.Request == offer.Request &&
        string.Equals(e.SenderHost, offer.SenderHost, StringComparison.OrdinalIgnoreCase) &&
        e.Principal == offer.Principal && e.Session == offer.Session;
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
        CancellationToken ct, Func<List<Entry>, string>? route = null) => RunAsync(async token =>
        {
            var name = Name(account, host);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (route is null) { await CheckLegacyAsync(account, host, token); }
                var (stored, document) = await ReadAsync(name, account, token);
                // A host-less retry checks its bound host's legacy mailbox, not the one the roster resolves now.
                if (route is not null) { await CheckLegacyAsync(account, route(document.Entries), token); }
                var result = change(document.Entries);
                if (!result.Changed) { return result.Receipt; }
                // The previous relay's entry has no Evidence member, so any rewrite it made would silently drop
                // evidence. It reads only version 2: a document holding evidence is written, and stays, version 3,
                // so an old replica's in-flight write misses its ETag and its retry or a rollback fails closed.
                // Relays before host-less puts read versions 2 and 3 and their entry has no Hostless member, so a
                // rewrite would drop the request's first-host pin and a retry could queue it on a second host.
                // Any host-less binding is written, and stays, version 4, which they refuse.
                var version = document.Entries.Any(e => e.Hostless) ? HostlessVersion :
                    document.Entries.Any(e => e.Evidence is not null) ? FencedVersion : document.Version;
                document = document with { Version = Math.Max(document.Version, version) };
                var bytes = JsonSerializer.SerializeToUtf8Bytes(document);
                // Reserve 31 bytes for null becoming a maximum-length JSON terminal timestamp.
                var retirementBytes = document.Entries.Where(e => e.State == Queued).Sum(e =>
                    Math.Max(0, 31 + DeliveredToHost.Length - Queued.Length + 2 - 4 * ((e.Capsule!.Length + 2) / 3)));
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
        if (document is not { Version: 2 or FencedVersion or HostlessVersion, Entries: not null } ||
            document.Entries.GroupBy(e => e?.TargetHost).Any(g => g.Count() > MaxMessages) ||
            // Evidence the previous relay could have rewritten was never fenced, so it is not custody.
            (document.Version == 2 && document.Entries.Any(e => e?.Evidence is not null)) ||
            // Likewise an unfenced host-less binding; bindings are never removed, so version 4 always holds one.
            document.Entries.Any(e => e?.Hostless == true) != (document.Version == HostlessVersion))
        { throw new InvalidDataException(); }
        var ids = new HashSet<(string, Guid)>();
        foreach (var e in document.Entries)
        {
            if (e is null || !Wire.IsDeviceId(e.TargetHost) || e.TargetHost != e.TargetHost.ToLowerInvariant() ||
                e.Request == Guid.Empty || !ids.Add((e.TargetHost, e.Request)) || !Wire.IsDeviceId(e.SenderHost) ||
                !Text(e.Principal) || !Text(e.Session) || e.Digest is not { Length: 64 } ||
                e.State is not (Queued or DeliveredToHost or FailedExpired or ExpiredRetention) ||
                (e.State is DeliveredToHost or FailedExpired ? e.TerminalAt is null : e.TerminalAt is not null) ||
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
        await CheckLegacyAsync(account, host, ct);
        return await ReadAsync(name, account, ct);
    }

    async Task<bool> CheckLegacyAsync(string account, string host, CancellationToken ct)
    {
        // Never mistake an earlier inert mailbox's accepted custody for an unknown request.
        var legacy = "messages/v1/" + Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes(account + "\n" + host.ToLowerInvariant())));
        return await store.ReadAsync(legacy, ct) is null ? true : throw new RelayQueueException("migration-required");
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
    static string Name(string account, string host) => Wire.IsDeviceId(host) ? Name(account) :
        throw new ArgumentException("Invalid relay message mailbox.");

    static string Name(string account)
    {
        if (account is not { Length: > 0 and <= 20 } || account.Any(c => c is < '0' or > '9'))
        { throw new ArgumentException("Invalid relay message mailbox."); }
        return "messages/v2/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account)));
    }
}
