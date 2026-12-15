using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Relay;

public sealed record Account(string Id, string Login);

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
    public (string Token, DateTimeOffset Expires) Issue(Account a, bool renewed = false)
    {
        var expires = DateTimeOffset.UtcNow + lifetime;
        var body = B64(renewed ? JsonSerializer.SerializeToUtf8Bytes(new { a = a.Id, l = a.Login, e = expires.ToUnixTimeSeconds(), r = 1 })
            : JsonSerializer.SerializeToUtf8Bytes(new { a = a.Id, l = a.Login, e = expires.ToUnixTimeSeconds() }));
        return ($"{body}.{B64(HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(body)))}", expires);
    }

    public Account? Validate(string? token) => Validate(token, out _, out _);

    public Account? Validate(string? token, out DateTimeOffset expires) => Validate(token, out expires, out _);

    // expires: the valid token's end, for renewal (TokenRenewal); default when it is not valid. renewed: TokenRenewal issued it.
    public Account? Validate(string? token, out DateTimeOffset expires, out bool renewed)
    {
        expires = default;
        renewed = false;
        var parts = token?.Split('.');
        if (parts is not { Length: 2 }) { return null; }
        try
        {
            var expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(parts[0]));
            if (!CryptographicOperations.FixedTimeEquals(expected, Unb64(parts[1]))) { return null; }
            var j = JsonDocument.Parse(Unb64(parts[0])).RootElement;
            var ends = DateTimeOffset.FromUnixTimeSeconds(j.GetProperty("e").GetInt64());
            if (ends < DateTimeOffset.UtcNow) { return null; }
            expires = ends;
            renewed = j.TryGetProperty("r", out var r) && r.ValueKind == JsonValueKind.Number && r.GetInt32() == 1;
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
