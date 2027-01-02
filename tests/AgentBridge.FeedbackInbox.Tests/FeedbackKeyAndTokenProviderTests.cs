using System.Buffers.Text;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.FeedbackInbox;
using Azure;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;
using Xunit;

namespace AgentBridge.FeedbackInbox.Tests;

// #6310: the key provider's vault binding and the GitHub token provider, with fakes only: synthetic keys, no vault, no GitHub.
public sealed class FeedbackKeyAndTokenProviderTests
{
    static readonly string Key = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    sealed class Vault(Func<string, string?, Response<KeyVaultSecret>> answer) : SecretClient
    {
        public readonly List<(string Name, string? Version)> Asked = [];
        public override Task<Response<KeyVaultSecret>> GetSecretAsync(string name, string? version = null, CancellationToken cancellationToken = default)
        {
            Asked.Add((name, version));
            return Task.FromResult(answer(name, version));
        }
    }

    sealed class NoResponse : Response
    {
        public override int Status => 200;
        public override string ReasonPhrase => "OK";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = "";
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => false;
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
        protected override bool TryGetHeader(string name, [NotNullWhen(true)] out string? value) { value = null; return false; }
        protected override bool TryGetHeaderValues(string name, [NotNullWhen(true)] out IEnumerable<string>? values) { values = null; return false; }
    }

    static Response<KeyVaultSecret> Secret(string value, string contentType = FeedbackSecretKeyProvider.ContentType) =>
        Response.FromValue(new KeyVaultSecret("feedback-recipient", value) { Properties = { ContentType = contentType } }, new NoResponse());

    static FeedbackSecretKeyProvider Provider(Vault vault, string secret = "feedback-recipient/0123456789abcdef") =>
        new(new Dictionary<string, string> { ["fb-test"] = secret }, FeedbackKeyVaultSecrets.Reader(vault));

    [Fact]
    public async Task The_key_is_read_from_the_pinned_vault_version_and_only_for_a_known_key_id()
    {
        var vault = new Vault((_, _) => Secret(Key));

        Assert.Equal(Base64Url.DecodeFromChars(Key), (await Provider(vault).GetAsync("fb-test", CancellationToken.None)).Bytes.ToArray());
        Assert.Equal([("feedback-recipient", (string?)"0123456789abcdef")], vault.Asked);
        await Assert.ThrowsAsync<FeedbackEnvelopeException>(() => Provider(vault).GetAsync("fb-other", CancellationToken.None));
    }

    // Not there yet, or the vault unreachable or refusing just now: transient, the report stays pending. No value in any message.
    [Theory]
    [InlineData(404)]
    [InlineData(403)]
    [InlineData(503)]
    public async Task An_unavailable_key_is_transient(int status)
    {
        var vault = new Vault((_, _) => throw new RequestFailedException(status, $"vault said no {Key}"));

        var e = await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => Provider(vault).GetAsync("fb-test", CancellationToken.None));
        Assert.DoesNotContain(Key, e.ToString());
    }

    [Fact]
    public async Task A_secret_of_another_content_type_is_refused_without_its_value()
    {
        var vault = new Vault((_, _) => Secret(Key, "text/plain"));

        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => Provider(vault).GetAsync("fb-test", CancellationToken.None));
        Assert.DoesNotContain(Key, e.ToString());
    }

    sealed class GitHub(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<(HttpRequestMessage Request, string Body)> Seen = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Seen.Add((request, body));
            return answer(request, body);
        }
    }

    const string Token = "ghs_synthetic-installation-token";
    sealed class Clock : TimeProvider
    {
        DateTimeOffset now = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    readonly Clock time = new();
    readonly RSA app = RSA.Create(2048);

    HttpResponseMessage Granted() => new(HttpStatusCode.Created)
    {
        Content = new StringContent($$"""{"token":"{{Token}}","expires_at":"{{time.GetUtcNow().AddHours(1):O}}"}""", Encoding.UTF8, "application/json"),
    };

    FeedbackGitHubAppTokenProvider Tokens(GitHub github) => new("12345", 678, _ => Task.FromResult(app.ExportRSAPrivateKeyPem()), github, time);

    // Least privilege: one installation token for the feedback repository alone, issues write and metadata read, bought with a
    // short JWT the app signs.
    [Fact]
    public async Task The_token_is_a_least_privilege_installation_token_bought_with_a_short_signed_jwt()
    {
        var github = new GitHub((_, _) => Granted());

        Assert.Equal(Token, await Tokens(github).GetAsync(CancellationToken.None));

        var (request, body) = Assert.Single(github.Seen);
        Assert.Equal((HttpMethod.Post, "https://api.github.com/app/installations/678/access_tokens"), (request.Method, request.RequestUri!.ToString()));
        using var ask = JsonDocument.Parse(body);
        Assert.Equal("""["slipgates-feedback"]""", ask.RootElement.GetProperty("repositories").GetRawText());
        Assert.Equal("""{"issues":"write","metadata":"read"}""", ask.RootElement.GetProperty("permissions").GetRawText());
        var jwt = request.Headers.Authorization!.Parameter!.Split('.');
        Assert.True(app.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), Base64Url.DecodeFromChars(jwt[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var claims = JsonDocument.Parse(Base64Url.DecodeFromChars(jwt[1]));
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        Assert.Equal(("12345", now - 60, now + 540), (claims.RootElement.GetProperty("iss").GetString(),
            claims.RootElement.GetProperty("iat").GetInt64(), claims.RootElement.GetProperty("exp").GetInt64()));
    }

    [Fact]
    public async Task The_token_is_kept_until_five_minutes_before_it_expires()
    {
        var github = new GitHub((_, _) => Granted());
        var tokens = Tokens(github);

        await tokens.GetAsync(CancellationToken.None);
        time.Advance(TimeSpan.FromMinutes(54));
        await tokens.GetAsync(CancellationToken.None);
        Assert.Single(github.Seen);
        time.Advance(TimeSpan.FromMinutes(1));
        await tokens.GetAsync(CancellationToken.None);
        Assert.Equal(2, github.Seen.Count);
    }

    // A success that cannot be read, or an app key the host cannot load just now: transient, and nothing of either is said.
    [Fact]
    public async Task An_unreadable_answer_or_an_unavailable_app_key_is_transient_and_says_nothing_of_either()
    {
        var github = new GitHub((_, _) => new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent($"{{\"token\":\"{Token}\",") });
        var unreadable = await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => Tokens(github).GetAsync(CancellationToken.None));
        Assert.DoesNotContain(Token, unreadable.ToString());

        var noKey = new FeedbackGitHubAppTokenProvider("12345", 678, _ => throw new RequestFailedException(503, $"vault body {Token}"), new GitHub((_, _) => Granted()), time);
        var unavailable = await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => noKey.GetAsync(CancellationToken.None));
        Assert.DoesNotContain(Token, unavailable.ToString());
        Assert.Null(unavailable.InnerException);
    }

    // A refused exchange is transient and says only its status: never the token, the key, the JWT or GitHub's body.
    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.InternalServerError)]
    public async Task A_refused_exchange_is_transient_and_carries_no_secret(HttpStatusCode status)
    {
        var github = new GitHub((_, _) => new HttpResponseMessage(status) { Content = new StringContent($"{{\"message\":\"{Token} body\"}}") });

        var e = await Assert.ThrowsAsync<FeedbackInboxTransientException>(() => Tokens(github).GetAsync(CancellationToken.None));
        var said = e.ToString();
        var jwt = github.Seen[0].Request.Headers.Authorization!.Parameter!;
        Assert.Contains($"{(int)status}", said);
        Assert.DoesNotContain(Token, said);
        Assert.DoesNotContain(jwt, said);
        Assert.DoesNotContain("PRIVATE KEY", said);
    }
}
