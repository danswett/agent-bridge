using System.Text;
using System.Text.Json;

namespace AgentBridge.Transport;

// A relay account token's expiry, read from its own payload (the relay's Tokens: base64url JSON {a, l, e} then its MAC). For
// saying when a sign-in ends, never for trusting it: the signature is the relay's to check, and a token it refuses is refused
// whatever this says. Null for anything not of that shape.
public static class RelayToken
{
    public static DateTimeOffset? ExpiresAt(string? token) => Read(token, p =>
        p.TryGetProperty("e", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : (DateTimeOffset?)null);

    // The device id the token is bound to (d; A3), so its holder knows its app needs a token of its own; null when it is not bound.
    public static string? Device(string? token) => Read(token, p =>
        p.TryGetProperty("d", out var d) && d.ValueKind == JsonValueKind.String && Wire.IsDeviceId(d.GetString()) ? d.GetString() : null);

    static T? Read<T>(string? token, Func<JsonElement, T?> read)
    {
        if (token?.Split('.') is not [{ Length: > 0 and <= 4096 } body, _]) { return default; }
        try
        {
            var padded = body.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            using var payload = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(padded)));
            return payload.RootElement.ValueKind == JsonValueKind.Object ? read(payload.RootElement) : default;
        }
        catch (Exception x) when (x is FormatException or JsonException or ArgumentException) { return default; }
    }
}
