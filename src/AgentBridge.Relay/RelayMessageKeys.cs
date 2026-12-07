using System.Text.Json;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// The account's trusted current roster for one operation; null when it cannot be read. The
// verifier is not mutated while the operation runs. The relay socket binding (X1) supplies it.
public interface IRelayMessageRoster
{
    Task<RosterVerifier?> CurrentAsync(string account, CancellationToken ct);
}

// Inert per-socket key wire seam: no startup registration, socket hook or capability advertisement.
// Account and publishing host come only from the authenticated peer, never from a control; the
// stored record is still checked against the trusted roster. Presence is never consulted, so an
// offline target resolves from its durable record, and a different version is visible, not resealed.
public sealed class RelayMessageKeys(RelayTargetKeyStore keys, IRelayMessageRoster roster, IRelayMessagePeer peer,
    ILogger<RelayMessageKeys> log, TimeProvider? time = null)
{
    // Base64 of the 65-byte point and the store's 72-byte DER bound.
    const int MaxPublicKey = 88, MaxSignature = 96;
    static readonly string[] PublishFields = ["t", "request", "generation", "keyVersion", "publicKey", "signature"];
    static readonly string[] ResolveFields = ["t", "request", "host", "keyVersion"];
    readonly TimeProvider clock = time ?? TimeProvider.System;

    public async Task HandleAsync(JsonElement message, CancellationToken ct = default)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct, peer.Disconnected);
        var request = Guid.TryParseExact(Text(message, "request"), "D", out var id) ? id : Guid.Empty;
        string? host = null, error = null;
        RelayTargetKey? key = null;
        try
        {
            var type = Text(message, "t");
            var publish = type == "message-key-publish";
            if (!publish && type != "message-key-resolve") { throw Refused("bad-request"); }
            Fields(message, publish ? PublishFields : ResolveFields, publish ? PublishFields : ["t", "request", "host"]);
            if (request == Guid.Empty) { throw Refused("bad-request"); }
            long? version = message.TryGetProperty("keyVersion", out var v)
                ? v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n > 0 ? n : throw Refused("bad-request")
                : null;
            if (publish)
            {
                var record = new RelayTargetKey(peer.Account, Text(message, "generation") ?? throw Refused("bad-request"),
                    peer.Device, version!.Value, Bytes(message, "publicKey", MaxPublicKey), Bytes(message, "signature", MaxSignature));
                await RequireApprovalAsync(lifetime.Token);
                host = peer.Device;
                key = await keys.PublishAsync(peer.Account, host, await TrustedAsync(lifetime.Token), record, lifetime.Token);
            }
            else
            {
                var target = Text(message, "host");
                if (target is null || !Wire.IsDeviceId(target) || target != target.ToLowerInvariant())
                { throw Refused("bad-request"); }
                await RequireApprovalAsync(lifetime.Token);
                host = target;
                key = await keys.LookupAsync(peer.Account, host, await TrustedAsync(lifetime.Token), version, lifetime.Token);
            }
        }
        // The key store has already logged its own fixed refusal code.
        catch (RelayKeyException e) { error = e.Code; }
        var result = new Dictionary<string, object?>
        {
            ["t"] = "message-key-result", ["request"] = request, ["host"] = host, ["error"] = error
        };
        if (key is not null)
        {
            // The full signed record, so a sender can verify it against its own roster copy.
            result["account"] = key.Account; result["generation"] = key.Generation; result["keyVersion"] = key.KeyVersion;
            result["publicKey"] = Convert.ToBase64String(key.PublicKey);
            result["signature"] = Convert.ToBase64String(key.Signature);
        }
        // Caller or disconnect cancellation propagates with no reply, even for a refusal: a sender need not
        // observe the token, so a stalled send cannot hold the operation and a late send is not success.
        lifetime.Token.ThrowIfCancellationRequested();
        await peer.SendAsync(result, lifetime.Token).WaitAsync(lifetime.Token);
        lifetime.Token.ThrowIfCancellationRequested();
    }

    async Task RequireApprovalAsync(CancellationToken ct)
    {
        if (peer.Kind != "host" || !await BoundedAsync(peer.ApprovedAsync, ct)) { throw Refused("not-approved"); }
    }

    async Task<RosterVerifier> TrustedAsync(CancellationToken ct) =>
        await BoundedAsync(t => roster.CurrentAsync(peer.Account, t), ct) ?? throw Refused("unavailable");

    // An approval or roster source need not observe cancellation: neither may hold the socket, and a result
    // that lands after its deadline is still late. A failed or late read is an outage, never evidence that
    // a host is unapproved; caller or disconnect cancellation propagates with no reply.
    async Task<T> BoundedAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct)
    {
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), clock);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
            timeout.Token.ThrowIfCancellationRequested();
            var result = await read(timeout.Token).WaitAsync(timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or TimeoutException or
            InvalidDataException or InvalidOperationException or JsonException or RosterFormatException or
            HttpRequestException or Azure.RequestFailedException or Azure.Identity.AuthenticationFailedException or
            OperationCanceledException)
        { throw Refused("unavailable"); }
    }

    RelayKeyException Refused(string code)
    {
        log.LogWarning("Relay message key control refused: {Code}", code);
        return new RelayKeyException(code);
    }

    // Exact members: no payload-supplied account, host or principal, and no last-wins duplicates.
    void Fields(JsonElement message, string[] allowed, string[] required)
    {
        if (message.ValueKind != JsonValueKind.Object) { throw Refused("bad-request"); }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in message.EnumerateObject())
        {
            if (!allowed.Contains(property.Name, StringComparer.Ordinal) || !seen.Add(property.Name))
            { throw Refused("bad-request"); }
        }
        if (!required.All(seen.Contains)) { throw Refused("bad-request"); }
    }

    byte[] Bytes(JsonElement message, string name, int max)
    {
        var text = Text(message, name);
        var bytes = new byte[max];
        if (text is null || text.Length > max || !Convert.TryFromBase64String(text, bytes, out var written))
        { throw Refused("bad-request"); }
        return bytes[..written];
    }

    static string? Text(JsonElement message, string name) =>
        message.ValueKind == JsonValueKind.Object && message.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
