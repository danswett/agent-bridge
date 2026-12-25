using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Relay;

// The relay end of a native push (#2442 A5a, docs/design/ios-push-path.md): a host's "apns-push" frame goes through
// the A3 gateway (fixed targets, frame shape, size, per-account and per-host rates) and then the A4 transport. The
// relay sends only for the sending host's own account. Nothing here logs: the token and the record stay out of logs.
public sealed class ApnsRelay(RelayOptions options, IHttpClientFactory http)
{
    public const string Capability = "apnsPushV1";
    // A frame whose registration account (top-level "account") is not the sending host's authenticated account (A3).
    public const string CrossAccount = "cross-account";
    static readonly TimeSpan MaxTtl = TimeSpan.FromDays(7);

    readonly ApnsGateway gateway = new(options);
    readonly ApnsTransport transport = new(http.CreateClient("apns"), Signer(options));

    // Advertised only where a native push has somewhere to go.
    public bool Advertised => options.ApnsTargets.Count > 0;

    public async Task<object> HandleAsync(string accountId, string hostId, long id, JsonElement m)
    {
        var (status, reason, unregistered) = await SendAsync(accountId, hostId, m);
        return new { t = "apns-push-result", id, status, reason, unregistered = unregistered?.ToUnixTimeMilliseconds() };
    }

    async Task<(string, string?, DateTimeOffset?)> SendAsync(string accountId, string hostId, JsonElement m)
    {
        if (!Advertised) { return (ApnsOutcome.Configuration, "no APNs targets are configured", null); }
        var priority = m.TryGetProperty("priority", out var p) && p.TryGetInt32(out var pv) ? pv : 10;
        var ttl = m.TryGetProperty("ttl", out var tl) && tl.TryGetInt32(out var tv) ? tv : 3600;
        string? collapse = m.TryGetProperty("collapseId", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
        if (priority is not (5 or 10) || ttl < 1 || ttl > MaxTtl.TotalSeconds || collapse is not null && Encoding.UTF8.GetByteCount(collapse) > 64
            || m.TryGetProperty("collapseId", out var cx) && cx.ValueKind is not (JsonValueKind.String or JsonValueKind.Null)
            || !m.TryGetProperty("apns", out var frame))
        {
            return (ApnsOutcome.Invalid, "malformed native push", null);
        }
        // The host names the registration's account; anything but its own (missing included) never reaches APNs.
        if (!m.TryGetProperty("account", out var acct) || acct.ValueKind != JsonValueKind.String || acct.GetString() != accountId)
        {
            return (CrossAccount, "the registration belongs to another account", null);
        }
        var outcome = gateway.Prepare(accountId, hostId, frame);
        if (outcome.Request is not { } request) { return (outcome.Status, outcome.Error, null); }
        var sent = await transport.SendAsync(request, new ApnsNotice(collapse, priority, DateTimeOffset.UtcNow.AddSeconds(ttl)));
        return (sent.Status, sent.Reason, sent.Unregistered);
    }

    static EcdsaApnsSigner? Signer(RelayOptions o)
    {
        if (o.ApnsTeamId is not { Length: > 0 } team || o.ApnsKeyId is not { Length: > 0 } key || o.ApnsSigningKey is not { Length: > 0 } pkcs8) { return null; }
        var ec = ECDsa.Create();
        ec.ImportPkcs8PrivateKey(Convert.FromBase64String(pkcs8), out _);
        return new EcdsaApnsSigner(team, key, ec);
    }
}
