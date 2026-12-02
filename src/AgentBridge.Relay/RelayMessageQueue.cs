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

// Inert storage foundation: callers must authenticate admission and durable host acknowledgements.
// No socket handler, background worker, default backend or DI registration activates this queue.
// Retained receipts make the byte ceiling a permanent mailbox lifetime bound until GC is added.
public sealed class RelayMessageQueue(IRosterStore store, ILogger<RelayMessageQueue> log, TimeProvider? time = null)
{
    public const int MaxDocumentBytes = 192 * 1024, MaxMessages = 1024, MaxCapsuleBytes = 16 * 1024;
    public const string Queued = "queued", DeliveredToHost = "delivered-to-host";
    readonly TimeProvider clock = time ?? TimeProvider.System;
    public sealed record Offer(Guid Request, string SenderHost, string Principal, string Session, byte[] Capsule);
    public sealed record Receipt(Guid Request, string State, string? Reason = null);
    public sealed record Delivery(Offer Message, DateTimeOffset AcceptedAt);
    sealed record Entry(Guid Request, string SenderHost, string Principal, string Session,
        string Digest, byte[]? Capsule, DateTimeOffset AcceptedAt, string State,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Reason = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateTimeOffset? ReceiptExpiresAt = null);
    sealed record Document(int Version, List<Entry> Entries);

    public Task<Receipt> AcceptAsync(string account, string host, Offer offer, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (offer.Request == Guid.Empty || !Wire.IsDeviceId(offer.SenderHost) ||
            !Text(offer.Principal) || !Text(offer.Session) || offer.Capsule is not { Length: > 0 and <= MaxCapsuleBytes })
        { throw new ArgumentException("Invalid relay message offer.", nameof(offer)); }
        offer = offer with { SenderHost = offer.SenderHost.ToLowerInvariant() };
        var capsule = offer.Capsule.ToArray();
        var digest = Convert.ToHexString(SHA256.HashData(capsule));
        return ChangeAsync(account, host, entries =>
        {
            if (entries.Find(e => e.Request == offer.Request) is { } prior)
            {
                if (prior.SenderHost != offer.SenderHost || prior.Principal != offer.Principal ||
                    prior.Session != offer.Session || prior.Digest != digest)
                { throw new RelayQueueException("request-conflict"); }
                return (new Receipt(prior.Request, prior.State, prior.Reason), false);
            }
            if (entries.Count >= MaxMessages) { throw new RelayQueueException("queue-bound"); }
            entries.Add(new(offer.Request, offer.SenderHost, offer.Principal, offer.Session,
                digest, capsule, clock.GetUtcNow(), Queued));
            return (new Receipt(offer.Request, Queued), true);
        }, ct);
    }

    // At most the oldest unacknowledged offer of each session; a reconnect reads the same heads.
    public Task<IReadOnlyList<Delivery>> PendingAsync(string account, string host, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            var (_, document) = await ReadAsync(Name(account, host), token);
            return (IReadOnlyList<Delivery>)document.Entries.Where(e => e.State == Queued)
                .DistinctBy(e => e.Session).Select(e => new Delivery(
                    new(e.Request, e.SenderHost, e.Principal, e.Session, e.Capsule!.ToArray()), e.AcceptedAt)).ToArray();
        }, ct);

    // The host argument must be the acknowledging socket's authenticated device, not message input.
    public Task<Receipt> AcknowledgeAsync(string account, string host, Guid request, CancellationToken ct = default) =>
        AcknowledgeAsync(account, host, request, null, ct);

    public Task<Receipt> AcknowledgeAsync(string account, string host, Guid request, string? session, CancellationToken ct = default) =>
        ChangeAsync(account, host, entries =>
        {
            var index = entries.FindIndex(e => e.Request == request);
            if (index < 0) { throw new RelayQueueException("not-found"); }
            var entry = entries[index];
            if (session is not null && entry.Session != session) { throw new RelayQueueException("request-conflict"); }
            if (entry.State != Queued) { return (new Receipt(request, entry.State, entry.Reason), false); }
            // Preserve the digest and binding after retirement so an old UUID cannot acquire new text.
            entries[index] = entry with { Capsule = null, State = DeliveredToHost };
            return (new Receipt(request, DeliveredToHost), true);
        }, ct);

    public Task<Receipt?> LookupAsync(string account, string host, string senderHost, string principal,
        Guid request, CancellationToken ct = default) => RunAsync(async token =>
        {
            var (_, document) = await ReadAsync(Name(account, host), token);
            var entry = document.Entries.Find(e => e.Request == request &&
                string.Equals(e.SenderHost, senderHost, StringComparison.OrdinalIgnoreCase) && e.Principal == principal);
            if (entry is null) { return null; }
            // Check ownership before retention so another sender cannot detect even an expired receipt.
            if (entry.ReceiptExpiresAt is { } expires && clock.GetUtcNow() >= expires)
            { throw new RelayQueueException("receipt-expired"); }
            return new Receipt(request, entry.State, entry.Reason);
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
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
                try
                {
                    if (!await durableLaneWrite(delivery, linked.Token).WaitAsync(linked.Token)) { continue; }
                }
                catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
                { log.LogWarning("Relay queue host confirmation timed out"); continue; }
                await AcknowledgeAsync(account, host, delivery.Message.Request, ct);
                confirmed++;
            }
        }
    }

    Task<Receipt> ChangeAsync(string account, string host, Func<List<Entry>, (Receipt Receipt, bool Changed)> change,
        CancellationToken ct) => RunAsync(async token =>
        {
            var name = Name(account, host);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                var (stored, document) = await ReadAsync(name, token);
                var result = change(document.Entries);
                if (!result.Changed) { return result.Receipt; }
                var bytes = JsonSerializer.SerializeToUtf8Bytes(document);
                // Retirement replaces the base64 string with null and lengthens the state.
                var retirementBytes = document.Entries.Where(e => e.State == Queued).Sum(e =>
                    Math.Max(0, DeliveredToHost.Length - Queued.Length + 2 - 4 * ((e.Capsule!.Length + 2) / 3)));
                if (bytes.Length + retirementBytes > MaxDocumentBytes) { throw new RelayQueueException("queue-bound"); }
                if (await store.WriteAsync(name, bytes, stored?.ETag, token) is not null) { return result.Receipt; }
            }
            throw new RelayQueueException("unavailable");
        }, ct);

    async Task<(StoredRoster? Stored, Document Document)> ReadAsync(string name, CancellationToken ct)
    {
        var stored = await store.ReadAsync(name, ct);
        if (stored is null) { return (null, new(1, [])); }
        if (stored.Body.Length is 0 or > MaxDocumentBytes) { throw new InvalidDataException(); }
        var document = JsonSerializer.Deserialize<Document>(stored.Body);
        if (document is not { Version: 1, Entries: not null } || document.Entries.Count > MaxMessages)
        { throw new InvalidDataException(); }
        var ids = new HashSet<Guid>();
        foreach (var e in document.Entries)
        {
            if (e is null || e.Request == Guid.Empty || !ids.Add(e.Request) || !Wire.IsDeviceId(e.SenderHost) ||
                !Text(e.Principal) || !Text(e.Session) || e.Digest is not { Length: 64 } ||
                e.State is not (Queued or DeliveredToHost or "delivered-to-session" or "failed") ||
                (e.State == "failed" ? e.Reason is not ("expired" or "queue-bound" or "target-ended" or "revoked" or "key-unavailable")
                    : e.Reason is not null) || (e.State == Queued && e.ReceiptExpiresAt is not null) ||
                (e.State == Queued ? e.Capsule is not { Length: > 0 and <= MaxCapsuleBytes } ||
                    Convert.ToHexString(SHA256.HashData(e.Capsule)) != e.Digest : e.Capsule is not null))
            { throw new InvalidDataException(); }
        }
        return (stored, document);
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
    static string Name(string account, string host)
    {
        if (account is not { Length: > 0 and <= 20 } || account.Any(c => c is < '0' or > '9') || !Wire.IsDeviceId(host))
        { throw new ArgumentException("Invalid relay message mailbox."); }
        return "messages/v1/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(account + "\n" + host.ToLowerInvariant())));
    }
}
