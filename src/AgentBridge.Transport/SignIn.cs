using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace AgentBridge.Transport;

public sealed record SignInResult(string Token, string AccountId, string Login);

// The device flow's refusal (#7608): the relay's OAuth error for the device code, such as expired_token or access_denied. The
// message keeps its "sign-in failed: " wording for the person; Error is what a reader classifies by.
public sealed class SignInRefusedException(string error) : InvalidOperationException($"sign-in failed: {error}")
{
    public string Error { get; } = error;
}

public static class SignIn
{
    // GitHub's device flow, through the relay: the relay holds the OAuth app's client id,
    // exchanges the GitHub token for its own account token, and keeps neither secret nor
    // GitHub token. show(userCode, verificationUri) tells the person what to enter where.
    // device: the id of the device signing in, so the relay binds the token to it and only its key can use it (A3); an older relay
    // ignores it and issues an unbound one.
    public static async Task<SignInResult> DeviceFlowAsync(HttpClient http, Uri relay, Action<string, string> show, CancellationToken ct = default, string? device = null)
    {
        var start = await http.PostAsync(new Uri(relay, "/v1/auth/device"), null, ct);
        start.EnsureSuccessStatusCode();
        var s = await start.Content.ReadFromJsonAsync<JsonElement>(ct);
        show(s.GetProperty("userCode").GetString()!, s.GetProperty("verificationUri").GetString()!);
        var deviceCode = s.GetProperty("deviceCode").GetString()!;
        var interval = s.GetProperty("interval").GetInt32();
        var deadline = DateTime.UtcNow.AddSeconds(s.GetProperty("expiresIn").GetInt32());
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), ct);
            var r = await http.PostAsJsonAsync(new Uri(relay, "/v1/auth/token"), device is null ? (object)new { deviceCode } : new { deviceCode, device }, ct);
            if (r.StatusCode == HttpStatusCode.Accepted)
            {
                if (await JsonOf(r, ct) is { } waiting && waiting.TryGetProperty("interval", out var i)) { interval = i.GetInt32(); }
                continue;
            }
            // The device flow's own refusal carries its OAuth error; any other failure (an empty 502 from the relay, say) keeps its status.
            if (!r.IsSuccessStatusCode)
            {
                if (await JsonOf(r, ct) is { } failed && failed.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                { throw new SignInRefusedException(error.GetString()!); }
                throw new HttpRequestException($"sign-in failed: the relay answered {(int)r.StatusCode}", null, r.StatusCode);
            }
            var j = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
            return new SignInResult(j.GetProperty("token").GetString()!, j.GetProperty("accountId").GetString()!, j.GetProperty("login").GetString()!);
        }
        throw new TimeoutException("sign-in code expired");
    }

    static async Task<JsonElement?> JsonOf(HttpResponseMessage r, CancellationToken ct)
    {
        // An object only: anything else (empty, not JSON, null, an array) is no answer of the flow's.
        try { return await r.Content.ReadFromJsonAsync<JsonElement>(ct) is { ValueKind: JsonValueKind.Object } j ? j : null; }
        catch (JsonException) { return null; }
    }
}
