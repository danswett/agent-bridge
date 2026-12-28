using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.FeedbackInbox;

// slipgates-feedback#10 (Eng m270, SRE FEEDBACK-DISPATCH-SRE-ANSWERS): GitHub drops our sub-hourly crons, so the feedback-dispatch
// Function starts the two workflows itself. It acts as the slipgates-dispatch GitHub App (Actions write, installed on two repos):
// it signs the App's JWT through Key Vault (sign; the key is non-exportable and never here), exchanges it for an installation token
// cut down to the one repository and Actions write, calls workflow_dispatch for one fixed workflow on main with no inputs, and
// revokes the token. Nothing from the triggering event reaches GitHub. Output names the target and a status code only.
public sealed class GitHubWorkflowDispatch(long appId, long installationId, Func<byte[], CancellationToken, Task<byte[]>> signSha256,
    HttpMessageHandler? handler = null, TimeProvider? time = null) : IDisposable
{
    public sealed record Target(string Repository, string Workflow);

    // The only workflows it may start.
    public static readonly Target Inbox = new("danswett/slipgates-feedback", "inbox.yml");
    public static readonly Target PublishPending = new("danswett/agent-bridge", "publish-pending.yml");

    readonly HttpClient http = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false })
    {
        BaseAddress = new Uri("https://api.github.com/"),
        DefaultRequestHeaders = { UserAgent = { new("slipgates-feedback-dispatch", "1") }, Accept = { new("application/vnd.github+json") } },
        Timeout = TimeSpan.FromSeconds(30),
    };

    public async Task DispatchAsync(Target target, CancellationToken ct = default)
    {
        if (target != Inbox && target != PublishPending) { throw new ArgumentException("not a dispatch target", nameof(target)); }
        var (token, granted) = await InstallationTokenAsync(target.Repository, ct);
        var failed = true;
        try
        {
            if (!granted) { throw new InvalidOperationException("installation token: unexpected grant"); }
            using var request = new HttpRequestMessage(HttpMethod.Post, $"repos/{target.Repository}/actions/workflows/{target.Workflow}/dispatches")
            { Content = JsonContent.Create(new { @ref = "main" }) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, ct);
            if (response.StatusCode != HttpStatusCode.NoContent) { throw new HttpRequestException($"dispatch {target.Workflow}: HTTP {(int)response.StatusCode}"); }
            failed = false;
        }
        finally
        {
            // A token left valid is a failure even after a good dispatch (a repeat dispatch is harmless); it never hides the first error.
            if (!await RevokeAsync(token) && !failed) { throw new InvalidOperationException("installation token: not revoked"); }
        }
    }

    // Two tries; true once GitHub confirms the token is gone (204).
    async Task<bool> RevokeAsync(string token)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var revoke = new HttpRequestMessage(HttpMethod.Delete, "installation/token");
            revoke.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            try
            {
                using var response = await http.SendAsync(revoke, CancellationToken.None);
                if (response.StatusCode == HttpStatusCode.NoContent) { return true; }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
        }
        return false;
    }

    // The token, and whether its grant is exactly the one asked for; a wrong grant is still revoked by the caller, never used.
    async Task<(string Token, bool Granted)> InstallationTokenAsync(string repository, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"app/installations/{installationId}/access_tokens")
        { Content = JsonContent.Create(new { repositories = new[] { repository.Split('/')[1] }, permissions = new { actions = "write" } }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await JwtAsync(ct));
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.Created) { throw new HttpRequestException($"installation token: HTTP {(int)response.StatusCode}"); }
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        // The grant must be exactly what was asked: Actions write (GitHub adds Metadata read), on that one repository.
        var root = json.RootElement;
        if (!root.TryGetProperty("token", out var t) || t.GetString() is not { Length: > 0 } token) { throw new InvalidOperationException("installation token: none returned"); }
        return (token, Granted(root, repository));
    }

    // Any wrong shape (a non-string value, a non-object repository) is a wrong grant, never an exception: the token is
    // already live, and only a returned grant reaches the caller's revoke (#7449, #7510).
    static bool Granted(JsonElement root, string repository)
    {
        try
        {
            return root.TryGetProperty("permissions", out var p) && p.ValueKind == JsonValueKind.Object
                && p.EnumerateObject().All(x => x.Name == "actions" && x.Value.GetString() == "write" || x.Name == "metadata" && x.Value.GetString() == "read")
                && p.TryGetProperty("actions", out _)
                && root.TryGetProperty("repositories", out var r) && r.ValueKind == JsonValueKind.Array && r.GetArrayLength() == 1
                && r[0].TryGetProperty("full_name", out var name) && name.GetString() == repository;
        }
        catch (InvalidOperationException) { return false; }
    }

    // A Storage BlobCreated event for a bundle in the feedback container, and nothing else, starts the inbox.
    public const string FeedbackPrefix = "/blobServices/default/containers/feedback/";
    public static bool IsFeedbackArrival(string? type, string? subject) =>
        type == "Microsoft.Storage.BlobCreated" && subject is { } s && s.StartsWith(FeedbackPrefix, StringComparison.Ordinal) && s.Length > FeedbackPrefix.Length;

    // RS256 over header.payload, signed by Key Vault; issued a minute back against clock skew, valid nine minutes (GitHub allows ten).
    async Task<string> JwtAsync(CancellationToken ct)
    {
        var now = (time ?? TimeProvider.System).GetUtcNow().ToUnixTimeSeconds();
        var unsigned = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { alg = "RS256", typ = "JWT" })) + "."
            + Base64Url(JsonSerializer.SerializeToUtf8Bytes(new { iat = now - 60, exp = now + 540, iss = appId.ToString(System.Globalization.CultureInfo.InvariantCulture) }));
        var signature = await signSha256(SHA256.HashData(Encoding.ASCII.GetBytes(unsigned)), ct);
        return unsigned + "." + Base64Url(signature);
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => http.Dispose();
}

// The Function's settings, none secret. Each is required and checked; a missing or malformed one fails the host at start, naming
// only the setting. The key id must be a Key Vault key (the identity may only sign with it), the client id the identity it runs as.
public sealed record DispatchSettings(long AppId, long InstallationId, Uri KeyId, string ClientId)
{
    public static DispatchSettings Read(Func<string, string?> get)
    {
        static Exception Bad(string name) => new InvalidOperationException($"feedback-dispatch: setting {name} is missing or invalid");
        var app = long.TryParse(get("DISPATCH_APP_ID"), out var a) && a > 0 ? a : throw Bad("DISPATCH_APP_ID");
        var installation = long.TryParse(get("DISPATCH_INSTALLATION_ID"), out var i) && i > 0 ? i : throw Bad("DISPATCH_INSTALLATION_ID");
        var key = Uri.TryCreate(get("DISPATCH_KEY_ID"), UriKind.Absolute, out var k) && k.Scheme == Uri.UriSchemeHttps && k.Query.Length == 0
            && k.Host.EndsWith(".vault.azure.net", StringComparison.OrdinalIgnoreCase) && k.AbsolutePath.StartsWith("/keys/", StringComparison.Ordinal) ? k : throw Bad("DISPATCH_KEY_ID");
        var client = Guid.TryParse(get("AZURE_CLIENT_ID"), out var c) ? c.ToString("D") : throw Bad("AZURE_CLIENT_ID");
        return new(app, installation, key, client);
    }
}
