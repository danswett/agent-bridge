using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Relay;

// Signs APNs provider tokens. Deployment supplies the key; it never reaches a host, app or log.
// Sign is ES256 over the data, as the 64-byte IEEE P1363 r||s a JWS needs.
public interface IApnsSigner { string TeamId { get; } string KeyId { get; } byte[] Sign(byte[] data); }

public sealed class EcdsaApnsSigner(string teamId, string keyId, ECDsa key) : IApnsSigner
{
    public string TeamId { get; } = teamId;
    public string KeyId { get; } = keyId;
    public byte[] Sign(byte[] data) => key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
}

public sealed record ApnsNotice(string? CollapseId = null, int Priority = 10, DateTimeOffset? Expires = null);

public sealed record ApnsDelivery(string Status, string Reason, DateTimeOffset? Unregistered = null)
{
    public const string Accepted = "accepted", Transient = "transient", InvalidRegistration = "invalid-registration",
        Configuration = "configuration", Rejected = "rejected";
}

// APNs provider transport (design ios-push-path.md A4). HTTP/2 only, token-based provider auth, typed
// outcomes. 200 means APNs accepted the notice, never that it was displayed. Nothing here logs, and no
// outcome carries the request URI or device token: APNs puts the token in the path.
public sealed class ApnsTransport(HttpClient http, IApnsSigner? signer, TimeProvider? clock = null)
{
    // Apple rejects tokens older than an hour and throttles refreshes more often than every 20 minutes.
    static readonly TimeSpan TokenLife = TimeSpan.FromMinutes(40);
    static readonly HashSet<string> ConfigurationReasons = new(StringComparer.Ordinal) {
        "BadCertificate", "BadCertificateEnvironment", "BadTopic", "DeviceTokenNotForTopic", "MissingProviderToken", "MissingTopic", "TopicDisallowed" };

    readonly TimeProvider clock = clock ?? TimeProvider.System;
    readonly Lock gate = new();
    (string Jwt, DateTimeOffset Minted)? cached;

    public async Task<ApnsDelivery> SendAsync(ApnsPrepared request, ApnsNotice? notice = null, CancellationToken cancel = default)
    {
        if (signer is null) { return new(ApnsDelivery.Configuration, "no APNs signing key is configured"); }
        notice ??= new();
        if (notice.CollapseId is { } id && Encoding.UTF8.GetByteCount(id) > 64) { return new(ApnsDelivery.Rejected, "collapse id over 64 bytes"); }
        var jwt = ProviderToken(signer);
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri(request.Origin, "/3/device/" + request.Token))
        { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionExact, Content = new ByteArrayContent(request.Body) };
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        message.Headers.Authorization = new AuthenticationHeaderValue("bearer", jwt);
        message.Headers.TryAddWithoutValidation("apns-topic", request.Topic);
        message.Headers.TryAddWithoutValidation("apns-push-type", "alert");
        message.Headers.TryAddWithoutValidation("apns-priority", notice.Priority == 5 ? "5" : "10");
        if (notice.CollapseId is { } collapse) { message.Headers.TryAddWithoutValidation("apns-collapse-id", collapse); }
        if (notice.Expires is { } expires) { message.Headers.TryAddWithoutValidation("apns-expiration", expires.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)); }

        HttpResponseMessage response;
        try { response = await http.SendAsync(message, cancel).ConfigureAwait(false); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !cancel.IsCancellationRequested) { return new(ApnsDelivery.Transient, "network"); }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.OK) { return new(ApnsDelivery.Accepted, "accepted"); }
            var (reason, timestamp) = Reason(await response.Content.ReadAsByteArrayAsync(cancel).ConfigureAwait(false));
            var code = (int)response.StatusCode;
            if (code == 410) { return new(ApnsDelivery.InvalidRegistration, reason, timestamp); }
            if (code == 429 || code >= 500) { return new(ApnsDelivery.Transient, reason); }
            // An auth failure never deletes a registration; drop the provider token so the next send mints afresh.
            if (code == 403) { lock (gate) { if (cached?.Jwt == jwt) { cached = null; } } return new(ApnsDelivery.Configuration, reason); }
            return new(ConfigurationReasons.Contains(reason) ? ApnsDelivery.Configuration : ApnsDelivery.Rejected, reason);
        }
    }

    string ProviderToken(IApnsSigner key)
    {
        var now = clock.GetUtcNow();
        lock (gate)
        {
            if (cached is { } c && now - c.Minted < TokenLife) { return c.Jwt; }
            var head = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "ES256", kid = key.KeyId }));
            var claims = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iss = key.TeamId, iat = now.ToUnixTimeSeconds() }));
            var signed = head + "." + claims;
            var jwt = signed + "." + Base64Url(key.Sign(Encoding.ASCII.GetBytes(signed)));
            cached = (jwt, now);
            return jwt;
        }
    }

    // Only Apple's own word-shaped reason codes are kept; anything else becomes "unknown".
    static (string Reason, DateTimeOffset? Timestamp) Reason(byte[] body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var reason = root.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String && r.GetString() is { Length: > 0 and <= 64 } s && s.All(char.IsAsciiLetter) ? s : "unknown";
            DateTimeOffset? at = root.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.Number && t.TryGetInt64(out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
            return (reason, at);
        }
        catch (JsonException) { return ("unknown", null); }
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
