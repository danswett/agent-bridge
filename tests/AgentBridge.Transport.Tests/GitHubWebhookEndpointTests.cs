using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S3b review: the endpoint through the real relay pipeline, whose general request-body limit is far smaller than a webhook.
public sealed class GitHubWebhookEndpointTests
{
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_signed_delivery_larger_than_the_general_body_limit_is_accepted_and_a_bad_signature_is_401()
    {
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            o.RoleSeats.Enabled = true;
            o.RoleSeats.Table = new RoleSeatTestTable();
            o.ReviewRecords.Enabled = true;
            o.ReviewRecords.Table = new RoleSeatTestTable();
            o.GitHubWebhook.Secret = "webhook-secret";
            o.GitHubWebhook.Installations = "42:danswett/agent-bridge=1";
        });
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            action = "opened", installation = new { id = 42 }, repository = new { full_name = "danswett/agent-bridge" },
            pull_request = new { number = 7293, draft = false, head = new { sha = new string('a', 40) }, body = new string('x', 64 * 1024) },
        });
        async Task<int> Post(string signature)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(relay.Url, "/v1/github/webhook")) { Content = new ByteArrayContent(body) };
            request.Headers.Add("X-GitHub-Event", "pull_request");
            request.Headers.Add("X-GitHub-Delivery", Guid.NewGuid().ToString("D"));
            request.Headers.Add("X-Hub-Signature-256", signature);
            return (int)(await relay.Http.SendAsync(request)).StatusCode;
        }
        Assert.Equal(202, await Post("sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("webhook-secret"), body))));
        Assert.Equal(401, await Post("sha256=" + new string('0', 64)));
    }
}
