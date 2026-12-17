using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Protocol;
using Azure;
using Azure.Identity;

namespace AgentBridge.Relay;

public sealed class LaunchClaimService(IRosterStore? store,
    Func<string, string, CancellationToken, Task<bool>> approvedHost,
    ILogger<LaunchClaimService> log, TimeProvider time)
{
    const int MaxClaims = 256;
    static readonly TimeSpan Renewal = TimeSpan.FromMinutes(5);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    sealed record Holder(string Device, string RequestId, string Reservation, string? SessionId,
        bool Legacy, DateTimeOffset Since, DateTimeOffset RenewedUntil);
    sealed record Document(int V, Dictionary<string, Holder> Claims);

    public async Task<JsonElement> HandleAsync(string account, string device, bool host, JsonElement message, CancellationToken ct = default)
    {
        var id = message.ValueKind == JsonValueKind.Object && message.TryGetProperty("id", out var i)
            && i.ValueKind == JsonValueKind.Number && i.TryGetInt64(out var number) ? number : 0;
        JsonElement Reply(string? error, Holder? holder = null) => JsonSerializer.SerializeToElement(new
        {
            t = "claim-result", id, error,
            holder = holder is null ? null : new
            {
                device = holder.Device, requestId = holder.RequestId, reservation = holder.Reservation,
                sessionId = holder.SessionId, legacy = holder.Legacy, since = holder.Since,
                renewedUntil = holder.RenewedUntil, state = holder.RenewedUntil <= time.GetUtcNow() ? "unknown" : "held",
            },
        });
        if (!host) { return Reply("needs-device-approval"); }
        string? Text(string name) => message.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (message.ValueKind != JsonValueKind.Object || id <= 0 ||
            message.EnumerateObject().Any(p => p.Name is not ("t" or "id" or "key" or "requestId" or "reservation" or "legacy" or "sessionId")) ||
            message.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != message.EnumerateObject().Count())
        {
            return Reply("bad-request");
        }
        var op = Text("t");
        var key = Text("key");
        var request = Text("requestId");
        var reservation = Text("reservation");
        var session = Text("sessionId");
        if (op is not ("claim-reserve" or "claim-renew" or "claim-release") || !LaunchClaims.Valid(key) ||
            !FleetSessionId.IsCanonical(request) || account is not { Length: > 0 and <= 20 } || !account.All(char.IsAsciiDigit) ||
            device is not { Length: > 0 and <= 128 } ||
            (op != "claim-reserve" && !Guid.TryParseExact(reservation, "N", out _)) ||
            (message.TryGetProperty("sessionId", out var sid) && sid.ValueKind != JsonValueKind.Null && !FleetSessionId.IsCanonical(session)) ||
            (message.TryGetProperty("legacy", out var legacyValue) && legacyValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False)))
        {
            return Reply("bad-request");
        }
        var legacy = message.TryGetProperty("legacy", out var l) && l.GetBoolean();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            if (!await approvedHost(account, device, timeout.Token)) { return Reply("needs-device-approval"); }
            if (store is null) { return Unavailable(); }
            var name = "launch-claims/v1/" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(account)));
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var stored = await store.ReadAsync(name, timeout.Token);
                var document = stored is null ? new Document(1, new(StringComparer.Ordinal))
                    : JsonSerializer.Deserialize<Document>(stored.Body, Json);
                if (document is not { V: 1, Claims: not null } || document.Claims.Count > MaxClaims ||
                    document.Claims.Any(p => !LaunchClaims.Valid(p.Key) || !Valid(p.Value)))
                {
                    return Unavailable();
                }
                document.Claims.TryGetValue(key!, out var holder);
                var now = time.GetUtcNow();
                if (op == "claim-reserve")
                {
                    // Expiry is uncertainty, not proof of exit. Legacy blockers follow the same rule.
                    if (holder is not null)
                    {
                        return holder.Device == device && holder.RequestId == request && holder.Legacy == legacy
                            ? Reply(null, holder) : Reply("claim-held", holder);
                    }
                    if (document.Claims.Count == MaxClaims) { return Reply("claim-full"); }
                    holder = new(device, request!, Guid.NewGuid().ToString("N"), session, legacy, now, now + Renewal);
                    document.Claims.Add(key!, holder);
                }
                else
                {
                    if (holder is null || holder.Device != device || holder.RequestId != request || holder.Reservation != reservation)
                    {
                        return Reply("not-holder");
                    }
                    if (op == "claim-release") { document.Claims.Remove(key!); holder = null; }
                    else
                    {
                        if (holder.SessionId is not null && session is not null && holder.SessionId != session) { return Reply("conflict"); }
                        var until = now + Renewal;
                        holder = holder with { SessionId = holder.SessionId ?? session,
                            RenewedUntil = holder.RenewedUntil > until ? holder.RenewedUntil : until };
                        document.Claims[key!] = holder;
                    }
                }
                var body = JsonSerializer.SerializeToUtf8Bytes(document, Json);
                if (body.Length > DeviceRoster.MaxStoredBytes) { return Reply("claim-full"); }
                // A shared-store ETag, not a local lock, fences every mutation across replicas.
                if (await store.WriteAsync(name, body, stored?.ETag, timeout.Token) is not null) { return Reply(null, holder); }
            }
            return Unavailable();
        }
        catch (Exception e) when (!ct.IsCancellationRequested &&
            e is IOException or JsonException or RequestFailedException or AuthenticationFailedException or HttpRequestException or OperationCanceledException or TimeoutException)
        {
            return Unavailable();
        }

        JsonElement Unavailable()
        {
            log.LogWarning("Launch claim operation unavailable");
            return Reply("unavailable");
        }
    }

    static bool Valid(Holder? holder) => holder is { Device.Length: > 0 and <= 128 } &&
        FleetSessionId.IsCanonical(holder.RequestId) && Guid.TryParseExact(holder.Reservation, "N", out _) &&
        (holder.SessionId is null || FleetSessionId.IsCanonical(holder.SessionId)) && holder.RenewedUntil >= holder.Since;
}
