using System.Buffers.Text;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.FeedbackInbox;

// #6310 (crash reports 2 of 4): FeedbackGitHubPrivateStore's credential, least privilege (docs/feedback-custody.md, "Standing
// access"): a GitHub App installation token for danswett/slipgates-feedback alone, with issues write and metadata read only,
// never repository administration or visibility. The app's private key (PEM, from the worker's vault through the host) signs a
// short JWT; the installation token it buys is kept until five minutes before it expires. Neither the key, the JWT nor the
// token is ever put in an exception or a log; a failed exchange says only its HTTP status, and is transient, so the report
// stays pending for the next poll.
public sealed class FeedbackGitHubAppTokenProvider : IFeedbackGitHubTokenProvider, IDisposable
{
    public const string Repository = "slipgates-feedback";
    static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(5);

    readonly string appId;
    readonly long installationId;
    readonly Func<CancellationToken, Task<string>> privateKeyPem;
    readonly TimeProvider time;
    readonly HttpClient http;
    readonly SemaphoreSlim gate = new(1, 1);
    (string Token, DateTimeOffset ExpiresAt)? held;

    public FeedbackGitHubAppTokenProvider(string appId, long installationId, Func<CancellationToken, Task<string>> privateKeyPem, TimeProvider? time = null)
        : this(appId, installationId, privateKeyPem, new HttpClientHandler { AllowAutoRedirect = false }, time) { }

    internal FeedbackGitHubAppTokenProvider(string appId, long installationId, Func<CancellationToken, Task<string>> privateKeyPem,
        HttpMessageHandler handler, TimeProvider? time = null)
    {
        if (appId.Length == 0 || !appId.All(char.IsAsciiDigit)) { throw new ArgumentException("The GitHub App id must be its number.", nameof(appId)); }
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(installationId);
        (this.appId, this.installationId, this.privateKeyPem, this.time) = (appId, installationId, privateKeyPem, time ?? TimeProvider.System);
        http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("slipgates-feedback-inbox");
    }

    public async Task<string> GetAsync(CancellationToken cancellationToken)
    {
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (held is { } h && time.GetUtcNow() < h.ExpiresAt - RenewBefore) { return h.Token; }
            using var request = new HttpRequestMessage(HttpMethod.Post, $"app/installations/{installationId}/access_tokens")
            {
                Content = JsonContent.Create(new Ask([Repository], new("write", "read"))),
            };
            string pem;
            // The host's key loader (the vault) failing just now is transient; what it threw is not carried on, as it may say more.
            try { pem = await privateKeyPem(cancellationToken); }
            catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            { throw new FeedbackInboxTransientException("The feedback inbox's GitHub App key is unavailable just now."); }
            request.Headers.Authorization = new("Bearer", Jwt(pem));
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
            HttpResponseMessage response;
            try { response = await http.SendAsync(request, cancellationToken); }
            catch (Exception e) when (e is HttpRequestException or IOException || e is TaskCanceledException && !cancellationToken.IsCancellationRequested)
            { throw new FeedbackInboxTransientException("GitHub cannot be reached for the feedback inbox's token just now."); }
            using (response)
            {
                if (response.StatusCode != HttpStatusCode.Created)
                {
                    throw new FeedbackInboxTransientException($"GitHub answered {(int)response.StatusCode} for the feedback inbox's installation token.");
                }
                Granted? granted;
                try { granted = await response.Content.ReadFromJsonAsync<Granted>(cancellationToken); }
                catch (Exception e) when (e is JsonException or NotSupportedException or IOException or HttpRequestException)
                { throw new FeedbackInboxTransientException("GitHub's installation token answer could not be read."); }
                if (granted is not { Token.Length: > 0, ExpiresAt: var expires } || expires <= time.GetUtcNow())
                {
                    throw new FeedbackInboxTransientException("GitHub's installation token answer was incomplete.");
                }
                held = (granted.Token, expires);
                return granted.Token;
            }
        }
        finally { gate.Release(); }
    }

    // RS256 over {iat: a minute ago for clock drift, exp: nine minutes on (GitHub allows ten), iss: the app}.
    string Jwt(string pem)
    {
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        var header = Base64Url.EncodeToString("""{"alg":"RS256","typ":"JWT"}"""u8);
        var payload = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(new Claims(now - 60, now + 540, appId)));
        using var rsa = RSA.Create();
        try { rsa.ImportFromPem(pem); }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        { throw new InvalidOperationException("The feedback inbox's GitHub App key is invalid."); }
        var signature = rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return $"{header}.{payload}.{Base64Url.EncodeToString(signature)}";
    }

    public void Dispose()
    {
        http.Dispose();
        gate.Dispose();
    }

    sealed record Claims([property: JsonPropertyName("iat")] long Iat, [property: JsonPropertyName("exp")] long Exp,
        [property: JsonPropertyName("iss")] string Iss);
    sealed record Permissions([property: JsonPropertyName("issues")] string Issues, [property: JsonPropertyName("metadata")] string Metadata);
    sealed record Ask([property: JsonPropertyName("repositories")] string[] Repositories,
        [property: JsonPropertyName("permissions")] Permissions Permissions);
    sealed record Granted([property: JsonPropertyName("token")] string? Token, [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);
}
