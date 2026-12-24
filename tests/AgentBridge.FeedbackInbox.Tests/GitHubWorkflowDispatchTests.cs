using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.FeedbackInbox;
using Xunit;

// slipgates-feedback#10: the feedback-dispatch Function starts exactly two fixed workflows as the slipgates-dispatch App, with a JWT
// signed elsewhere (Key Vault), a token cut down to one repository and Actions write, and the token revoked after.
public sealed class GitHubWorkflowDispatchTests
{
    readonly RSA key = RSA.Create(2048);
    readonly FixedTime time = new(new DateTimeOffset(2026, 12, 15, 6, 0, 0, TimeSpan.Zero));

    GitHubWorkflowDispatch Dispatch(Fake api) => new(42, 7, (digest, _) =>
        Task.FromResult(key.SignHash(digest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)), api, time);

    [Fact]
    public async Task It_signs_the_app_jwt_takes_a_one_repo_actions_token_dispatches_on_main_and_revokes()
    {
        var api = new Fake();
        using var dispatch = Dispatch(api);
        await dispatch.DispatchAsync(GitHubWorkflowDispatch.Inbox);

        Assert.Equal(["POST /app/installations/7/access_tokens", "POST /repos/danswett/slipgates-feedback/actions/workflows/inbox.yml/dispatches", "DELETE /installation/token"],
            api.Calls.Select(c => c.Line));
        var jwt = api.Calls[0].Auth.Split('.');
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes(jwt[0] + "." + jwt[1]), Bytes(jwt[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        using var payload = JsonDocument.Parse(Bytes(jwt[1]));
        Assert.Equal(("42", time.GetUtcNow().ToUnixTimeSeconds() - 60, time.GetUtcNow().ToUnixTimeSeconds() + 540),
            (payload.RootElement.GetProperty("iss").GetString(), payload.RootElement.GetProperty("iat").GetInt64(), payload.RootElement.GetProperty("exp").GetInt64()));
        Assert.Equal("""{"repositories":["slipgates-feedback"],"permissions":{"actions":"write"}}""", api.Calls[0].Body);
        Assert.Equal(("ghs_fixture", """{"ref":"main"}"""), (api.Calls[1].Auth, api.Calls[1].Body));
        Assert.Equal("ghs_fixture", api.Calls[2].Auth);
    }

    [Theory]
    [InlineData("contents")]
    [InlineData("repos")]
    [InlineData("dispatch")]
    public async Task A_wider_grant_or_a_failed_dispatch_dispatches_nothing_more_and_still_revokes(string fault)
    {
        var api = new Fake
        {
            Permissions = fault == "contents" ? new() { ["actions"] = "write", ["contents"] = "write" } : new() { ["actions"] = "write" },
            Repositories = fault == "repos" ? ["danswett/slipgates-feedback", "danswett/agent-bridge"] : ["danswett/slipgates-feedback"],
            DispatchStatus = fault == "dispatch" ? HttpStatusCode.NotFound : HttpStatusCode.NoContent,
        };
        using var dispatch = Dispatch(api);
        await Assert.ThrowsAnyAsync<Exception>(() => dispatch.DispatchAsync(GitHubWorkflowDispatch.Inbox));
        Assert.Equal(fault == "dispatch" ? 1 : 0, api.Calls.Count(c => c.Line.EndsWith("/dispatches", StringComparison.Ordinal)));
        Assert.Equal("DELETE /installation/token", api.Calls[^1].Line);
        await Assert.ThrowsAsync<ArgumentException>(() => dispatch.DispatchAsync(new("danswett/agent-bridge", "ci.yml")));
    }

    // #7449 (#7510 P3): a grant whose shape is wrong once the token is in hand is a wrong grant, so the token is still revoked.
    [Theory]
    [InlineData("""{"token":"ghs_fixture","permissions":{"actions":1},"repositories":[{"full_name":"danswett/slipgates-feedback"}]}""")]
    [InlineData("""{"token":"ghs_fixture","permissions":{"actions":"write"},"repositories":[1]}""")]
    [InlineData("""{"token":"ghs_fixture","permissions":{"actions":"write"},"repositories":[{"full_name":7}]}""")]
    public async Task A_malformed_grant_dispatches_nothing_and_still_revokes(string grant)
    {
        var api = new Fake { GrantBody = grant };
        using var dispatch = Dispatch(api);
        Assert.Contains("unexpected grant", (await Assert.ThrowsAsync<InvalidOperationException>(() => dispatch.DispatchAsync(GitHubWorkflowDispatch.Inbox))).Message);
        Assert.Equal(["POST /app/installations/7/access_tokens", "DELETE /installation/token"], api.Calls.Select(c => c.Line));
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task A_token_is_revoked_with_one_retry_and_a_dispatch_whose_token_stays_valid_fails(int revokeFailures, bool succeeds)
    {
        var api = new Fake { RevokeFailures = revokeFailures };
        using var dispatch = Dispatch(api);
        var run = dispatch.DispatchAsync(GitHubWorkflowDispatch.Inbox);
        if (succeeds) { await run; } else { Assert.DoesNotContain("ghs_", (await Assert.ThrowsAsync<InvalidOperationException>(() => run)).Message); }
        Assert.Equal(2, api.Calls.Count(c => c.Line == "DELETE /installation/token"));
    }

    [Fact]
    public void Only_a_bundle_in_the_feedback_container_is_an_arrival_and_every_setting_is_checked()
    {
        Assert.True(GitHubWorkflowDispatch.IsFeedbackArrival("Microsoft.Storage.BlobCreated", "/blobServices/default/containers/feedback/blobs/abc"));
        Assert.False(GitHubWorkflowDispatch.IsFeedbackArrival("Microsoft.Storage.BlobDeleted", "/blobServices/default/containers/feedback/blobs/abc"));
        Assert.False(GitHubWorkflowDispatch.IsFeedbackArrival("Microsoft.Storage.BlobCreated", "/blobServices/default/containers/other/blobs/abc"));
        var good = new Dictionary<string, string?> { ["DISPATCH_APP_ID"] = "42", ["DISPATCH_INSTALLATION_ID"] = "7",
            ["DISPATCH_KEY_ID"] = "https://kv-x.vault.azure.net/keys/slipgates-dispatch", ["AZURE_CLIENT_ID"] = "0f0e0d0c-0b0a-4908-8706-050403020100" };
        Assert.Equal(42, DispatchSettings.Read(n => good[n]).AppId);
        foreach (var (name, bad) in new[] { ("DISPATCH_APP_ID", "0"), ("DISPATCH_INSTALLATION_ID", null), ("DISPATCH_KEY_ID", "https://kv-x.vault.azure.net/secrets/x"),
            ("DISPATCH_KEY_ID", "https://evil.example/keys/x"), ("AZURE_CLIENT_ID", "me") })
        {
            var settings = new Dictionary<string, string?>(good) { [name] = bad };
            Assert.Contains(name, Assert.Throws<InvalidOperationException>(() => DispatchSettings.Read(n => settings[n])).Message);
        }
    }

    sealed class FixedTime(DateTimeOffset now) : TimeProvider { public override DateTimeOffset GetUtcNow() => now; }

    static byte[] Bytes(string base64Url) => Convert.FromBase64String(base64Url.Replace('-', '+').Replace('_', '/').PadRight((base64Url.Length + 3) / 4 * 4, '='));

    sealed class Fake : HttpMessageHandler
    {
        public readonly List<(string Line, string Auth, string Body)> Calls = [];
        public Dictionary<string, string> Permissions { get; init; } = new() { ["actions"] = "write", ["metadata"] = "read" };
        public string[] Repositories { get; init; } = ["danswett/slipgates-feedback"];
        public HttpStatusCode DispatchStatus { get; init; } = HttpStatusCode.NoContent;
        public int RevokeFailures { get; set; }
        public string? GrantBody { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            var line = $"{request.Method} {request.RequestUri.AbsolutePath}";
            Calls.Add((line, request.Headers.Authorization!.Parameter!, request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)));
            return line switch
            {
                "POST /app/installations/7/access_tokens" => new(HttpStatusCode.Created)
                {
                    Content = new StringContent(GrantBody ?? JsonSerializer.Serialize(new { token = "ghs_fixture", permissions = Permissions,
                        repositories = Repositories.Select(r => new { full_name = r }) }))
                },
                "DELETE /installation/token" => new(RevokeFailures-- > 0 ? HttpStatusCode.InternalServerError : HttpStatusCode.NoContent),
                _ when line.EndsWith("/dispatches", StringComparison.Ordinal) => new(DispatchStatus),
                _ => throw new InvalidOperationException("unexpected " + line),
            };
        }
    }
}
