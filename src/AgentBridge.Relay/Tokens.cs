using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Transport;

namespace AgentBridge.Relay;

public sealed record Account(string Id, string Login);

// What a valid token says besides its account (A3, Eng m200/m201). Device: the device id it is bound to (d), whose key alone may use
// it; null for a token from before binding. App: issued to a host's app (k = "app"), for kind app only, and never renewed.
// Host: an app token's host device (h), whose removal from the account's roster ends it (Eng m210).
public sealed record TokenClaims(DateTimeOffset Expires, bool Renewed = false, string? Device = null, bool App = false, string? Host = null);

// Relay account tokens: HMAC-signed, stateless. The relay never stores GitHub tokens.
public sealed class Tokens
{
    readonly byte[] key;
    readonly TimeSpan lifetime;

    public Tokens(RelayOptions o, ILogger<Tokens> log)
    {
        lifetime = o.TokenLifetime;
        if (string.IsNullOrEmpty(o.TokenKey))
        {
            log.LogWarning("Relay:TokenKey is not set; tokens will not survive a restart");
            key = RandomNumberGenerator.GetBytes(32);
        }
        else { key = Convert.FromBase64String(o.TokenKey); }
    }

    // renewed: issued by TokenRenewal rather than a sign-in, which the token then says (r), so a machine that first connects with one
    // is marked in the account's machine list (Eng m201).
    // device: bind it to that device id. app: an app's token. until: an earlier end than TokenLifetime (an app's never outlasts its host's).
    public (string Token, DateTimeOffset Expires) Issue(Account a, bool renewed = false, string? device = null, bool app = false, DateTimeOffset? until = null, string? host = null)
    {
        var expires = DateTimeOffset.UtcNow + lifetime;
        if (until < expires) { expires = until.Value; }
        var claims = new Dictionary<string, object> { ["a"] = a.Id, ["l"] = a.Login, ["e"] = expires.ToUnixTimeSeconds() };
        if (renewed) { claims["r"] = 1; }
        if (device is not null) { claims["d"] = device; }
        if (app) { claims["k"] = "app"; }
        if (host is not null) { claims["h"] = host; }
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(claims));
        return ($"{body}.{B64(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(body)))}", expires);
    }

    public Account? Validate(string? token) => Validate(token, out _, out _);

    public Account? Validate(string? token, out DateTimeOffset expires) => Validate(token, out expires, out _);

    public Account? Validate(string? token, out DateTimeOffset expires, out bool renewed)
    {
        var account = Validate(token, out TokenClaims? claims);
        (expires, renewed) = claims is null ? (default, false) : (claims.Expires, claims.Renewed);
        return account;
    }

    // claims: the valid token's end and what else it says (TokenClaims); null when it is not valid. A d that is not a device id, or a k
    // other than "app", is not a token this relay issued in that shape, so the token is not valid.
    public Account? Validate(string? token, out TokenClaims? claims)
    {
        claims = null;
        var parts = token?.Split('.');
        if (parts is not { Length: 2 }) { return null; }
        try
        {
            var expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(parts[0]));
            if (!CryptographicOperations.FixedTimeEquals(expected, Unb64(parts[1]))) { return null; }
            var j = JsonDocument.Parse(Unb64(parts[0])).RootElement;
            var ends = DateTimeOffset.FromUnixTimeSeconds(j.GetProperty("e").GetInt64());
            if (ends < DateTimeOffset.UtcNow) { return null; }
            var renewed = j.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.Number && r.GetInt32() == 1;
            string? device = null;
            if (j.TryGetProperty("d", out var d) && !(d.ValueKind == JsonValueKind.String && Wire.IsDeviceId(device = d.GetString()))) { return null; }
            var app = j.TryGetProperty("k", out var k);
            if (app && !(k.ValueKind == JsonValueKind.String && k.GetString() == "app")) { return null; }
            // An app token names its host and its own device; nothing else names a host.
            string? host = null;
            if (j.TryGetProperty("h", out var h) ? !app || !(h.ValueKind == JsonValueKind.String && Wire.IsDeviceId(host = h.GetString())) : app) { return null; }
            if (app && device is null) { return null; }
            claims = new TokenClaims(ends, renewed, device, app, host);
            return new Account(j.GetProperty("a").GetString()!, j.GetProperty("l").GetString()!);
        }
        catch (Exception e) when (e is FormatException or JsonException or KeyNotFoundException) { return null; }
    }

    static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static byte[] Unb64(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(s + new string('=', (4 - s.Length % 4) % 4));
    }
}
