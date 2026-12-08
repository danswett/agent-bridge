using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ReceiptCommandTests
{
    const string Head = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Comment = "https://github.com/danswett/agent-bridge/pull/7#issuecomment-123";
    static readonly string Pem = MakePem();
    static string MakePem() { using var rsa = RSA.Create(2048); return rsa.ExportRSAPrivateKeyPem(); }
    readonly StringWriter output = new();
    readonly List<(string Method, string Path, string Body)> calls = [];

    int Run(string[]? changes = null, Func<HttpRequestMessage, HttpResponseMessage>? respond = null,
        string? environmentPin = null, Func<string, string>? readKey = null)
    {
        var options = new Dictionary<string, string>
        {
            ["pr"] = "7", ["head"] = Head, ["comment-url"] = Comment,
            ["receipt"] = "independent-review=claude-sonnet-5.5,independent-review-2=gpt-6.1-sol"
        };
        for (var i = 0; i < (changes?.Length ?? 0); i += 2) options[changes![i]] = changes[i + 1];
        using var http = new HttpClient(new Fake(request =>
        {
            Assert.Equal("https", request.RequestUri!.Scheme);
            Assert.Equal("api.github.com", request.RequestUri.Host);
            calls.Add((request.Method.Method, request.RequestUri.AbsolutePath,
                request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? ""));
            return respond?.Invoke(request) ?? Reply(request);
        }));
        return ReceiptCommand.Run(options.SelectMany(p => p.Key == "dry-run" ? new[] { "--dry-run" } : new[] { "--" + p.Key, p.Value }).ToArray(),
            output, http, _ => environmentPin, readKey ?? (path => path == "fixture.pem" ? Pem : throw new IOException()));
    }

    static HttpResponseMessage Reply(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var (status, body) = path switch
        {
            "/repos/danswett/agent-bridge/installation" => (200, """{"id":42}"""),
            "/app/installations/42/access_tokens" => (201, """{"token":"fixture-token"}"""),
            "/repos/danswett/agent-bridge/pulls/7" => (200, JsonSerializer.Serialize(new { state = "open", head = new { sha = Head } })),
            "/installation/token" => (204, ""),
            _ => (201, """{"creator":{"login":"agent-bridge-receipts[bot]"}}""")
        };
        return new((HttpStatusCode)status) { Content = new StringContent(body) };
    }

    [Theory]
    [InlineData("head", "abc1234")]
    [InlineData("head", "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("pr", "0")]
    [InlineData("repo", "bad/repo/extra")]
    [InlineData("comment-url", "https://github.com/danswett/agent-bridge/pull/8#issuecomment-1")]
    [InlineData("comment-url", "https://github.com/evil/agent-bridge/pull/7#issuecomment-1")]
    [InlineData("receipt", "merge-rule=claude-sonnet-5.5")]
    [InlineData("receipt", "independent-review=a,independent-review=b")]
    [InlineData("receipt", "independent-review=claude sonnet")]
    [InlineData("receipt", "")]
    [InlineData("summary", "xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx")]
    [InlineData("summary", "bad\nsummary")]
    [InlineData("app-id", "../42")]
    [InlineData("unknown", "value")]
    public void Invalid_arguments_refuse_before_reading_any_key_or_sending(string name, string value)
    {
        Assert.Equal(2, Run([name, value], readKey: _ => throw new Xunit.Sdk.XunitException("key read")));
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(null, null, 2)]
    [InlineData(null, "missing.pem", 2)]
    [InlineData("missing.pem", "fixture.pem", 2)]
    [InlineData(null, "fixture.pem", 0)]
    [InlineData("fixture.pem", "missing.pem", 0)]
    public void Only_an_explicit_or_environment_pin_is_used(string? key, string? env, int expected)
    {
        var changes = key is null ? Array.Empty<string>() : new[] { "key-path", key };
        Assert.Equal(expected, Run(changes, environmentPin: env));
        Assert.DoesNotContain("PRIVATE KEY", output.ToString());
        Assert.DoesNotContain("fixture-token", output.ToString());
        if (expected != 0) Assert.Empty(calls);
    }

    [Fact]
    public void Dry_run_signs_offline_without_disclosing_the_key()
    {
        Assert.Equal(0, Run(["key-path", "fixture.pem", "dry-run", ""]));
        Assert.Empty(calls);
        Assert.Contains("jwt ok: 3 parts", output.ToString());
        Assert.Contains("independent-review-2 = success: Reviewed by gpt-6.1-sol", output.ToString());
        Assert.Contains("aaaaaaaa (PR 7)", output.ToString());
        Assert.DoesNotContain(Pem, output.ToString());
        Assert.DoesNotContain("PRIVATE KEY", output.ToString());
    }

    [Fact]
    public void Invalid_key_material_is_refused_without_network_or_material_in_errors()
    {
        Assert.Equal(2, Run(["key-path", "fixture.pem"], readKey: _ => "invalid-private-material"));
        Assert.Empty(calls);
        Assert.DoesNotContain("invalid-private-material", output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_missing_or_directory_pin_is_refused_without_environment_fallback_or_network(bool directory)
    {
        var pin = directory ? AppContext.BaseDirectory : Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}.pem");
        using var http = new HttpClient(new Fake(_ => throw new Xunit.Sdk.XunitException("network")));
        Assert.Equal(2, ReceiptCommand.Run(["--pr", "7", "--head", Head, "--comment-url", Comment,
            "--receipt", "independent-review=claude-sonnet-5.5", "--key-path", pin], output, http,
            _ => throw new Xunit.Sdk.XunitException("environment fallback")));
        Assert.Contains("the explicit pin must name an existing file; no fallback", output.ToString());
    }

    [Fact]
    public void Revocation_failure_alone_makes_successful_posts_fail_the_command()
    {
        Assert.Equal(1, Run(["key-path", "fixture.pem"], request =>
            request.Method == HttpMethod.Delete ? new(HttpStatusCode.Forbidden) : Reply(request)));
        Assert.Equal(2, calls.Count(c => c.Path.Contains("/statuses/", StringComparison.Ordinal)));
        Assert.Contains("token revocation FAILED", output.ToString());
    }

    [Fact]
    public void Successful_publication_signs_a_JWT_posts_both_exact_head_receipts_and_revokes()
    {
        Assert.Equal(0, Run(["key-path", "fixture.pem"], request =>
        {
            var auth = request.Headers.Authorization!;
            Assert.Equal("Bearer", auth.Scheme);
            if (calls.Count == 1)
            {
                var parts = auth.Parameter!.Split('.');
                using var rsa = RSA.Create(); rsa.ImportFromPem(Pem);
                static byte[] Decode(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
                Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]), Decode(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
                using var payload = JsonDocument.Parse(Decode(parts[1]));
                Assert.Equal("5676335", payload.RootElement.GetProperty("iss").GetString());
                Assert.Equal(600, payload.RootElement.GetProperty("exp").GetInt64() - payload.RootElement.GetProperty("iat").GetInt64());
            }
            else if (calls.Count > 2) Assert.Equal("fixture-token", auth.Parameter);
            return Reply(request);
        }));
        Assert.Equal(6, calls.Count);
        Assert.Contains("\"repositories\":[\"agent-bridge\"]", calls[1].Body);
        Assert.Contains("\"statuses\":\"write\"", calls[1].Body);
        Assert.All(calls.Skip(3).Take(2), (call, index) =>
        {
            Assert.Equal(("POST", "/repos/danswett/agent-bridge/statuses/" + Head), (call.Method, call.Path));
            var context = index == 0 ? "independent-review" : "independent-review-2";
            var model = index == 0 ? "claude-sonnet-5.5" : "gpt-6.1-sol";
            Assert.Equal(JsonSerializer.Serialize(new { state = "success", context,
                description = $"Reviewed by {model}; read in full, no findings", target_url = Comment }), call.Body);
        });
        Assert.Equal(("DELETE", "/installation/token"), (calls[^1].Method, calls[^1].Path));
        Assert.DoesNotContain("fixture-token", output.ToString());
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("closed")]
    [InlineData("malformed")]
    [InlineData("http")]
    public void A_bad_pull_response_posts_nothing_and_still_revokes(string failure)
    {
        Assert.NotEqual(0, Run(["key-path", "fixture.pem"], request => request.RequestUri!.AbsolutePath.EndsWith("/pulls/7", StringComparison.Ordinal)
            ? new HttpResponseMessage(failure == "http" ? HttpStatusCode.Forbidden : HttpStatusCode.OK)
            { Content = new StringContent(failure == "malformed" ? "not-json" : JsonSerializer.Serialize(new { state = failure == "closed" ? "closed" : "open", head = new { sha = failure == "closed" ? Head : "old" } })) }
            : Reply(request)));
        Assert.DoesNotContain(calls, c => c.Path.Contains("/statuses/", StringComparison.Ordinal));
        Assert.Equal("DELETE", calls[^1].Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_or_uncertain_posts_are_not_retried_and_revocation_failure_is_not_success(bool uncertain)
    {
        Assert.NotEqual(0, Run(["key-path", "fixture.pem"], request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/statuses/", StringComparison.Ordinal))
            {
                if (uncertain) throw new HttpRequestException("fixture-token");
                return new(HttpStatusCode.Forbidden);
            }
            return request.Method == HttpMethod.Delete ? new(HttpStatusCode.Forbidden) : Reply(request);
        }));
        Assert.Equal(uncertain ? 1 : 2, calls.Count(c => c.Path.Contains("/statuses/", StringComparison.Ordinal)));
        Assert.Equal("DELETE", calls[^1].Method);
        Assert.DoesNotContain("fixture-token", output.ToString());
    }

    sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(respond(request));
    }
}
