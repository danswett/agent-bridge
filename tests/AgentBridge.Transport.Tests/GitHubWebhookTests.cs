using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S3a (review-records.md): a GitHub webhook delivery is a hint only, accepted with a valid signature over the exact body, for
// pull_request opened, synchronize or ready_for_review, once per delivery ID within the replay window.
public sealed class GitHubWebhookTests
{
    static readonly byte[] Secret = Encoding.UTF8.GetBytes("webhook-secret");
    static readonly string Head = new('e', 40);

    static byte[] Body(string action = "synchronize", object? overrides = null, string? head = null, bool draft = false) => JsonSerializer.SerializeToUtf8Bytes(overrides ?? new
    {
        action, installation = new { id = 42 }, repository = new { full_name = "danswett/agent-bridge" },
        pull_request = new { number = 7291, draft, head = new { sha = head ?? Head } },
    });

    static string Sign(byte[] body, byte[]? secret = null) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(secret ?? Secret, body));

    [Fact]
    public void Only_a_signature_over_the_exact_body_with_the_secret_verifies()
    {
        var body = Body();
        Assert.True(GitHubWebhook.Verify(Secret, body, Sign(body)));
        Assert.False(GitHubWebhook.Verify(Secret, body, Sign(body, Encoding.UTF8.GetBytes("other"))));
        Assert.False(GitHubWebhook.Verify(Secret, [.. body, (byte)' '], Sign(body)));
        Assert.False(GitHubWebhook.Verify(Secret, body, Sign(body)[7..]));
        Assert.False(GitHubWebhook.Verify(Secret, body, "sha256=" + new string('z', 64)));
        Assert.False(GitHubWebhook.Verify(Secret, body, null));
        Assert.False(GitHubWebhook.Verify([], body, Sign(body, [])));
    }

    [Fact]
    public void Only_a_new_head_on_a_pull_request_is_a_hint()
    {
        var hint = GitHubWebhook.Parse("pull_request", Body());
        Assert.Equal(new GitHubWebhook.Hint(42, "danswett/agent-bridge", 7291, Head, "synchronize", false), hint);
        Assert.NotNull(GitHubWebhook.Parse("pull_request", Body("opened", draft: true)));
        Assert.NotNull(GitHubWebhook.Parse("pull_request", Body("ready_for_review")));
        Assert.Null(GitHubWebhook.Parse("pull_request", Body("closed")));
        Assert.Null(GitHubWebhook.Parse("push", Body()));
        Assert.Null(GitHubWebhook.Parse("pull_request", Body(head: Head.ToUpperInvariant())));
        Assert.Null(GitHubWebhook.Parse("pull_request", Body(overrides: new { action = "opened", repository = new { full_name = "danswett/agent-bridge" } })));
        Assert.Null(GitHubWebhook.Parse("pull_request", "not json"u8));
        Assert.Equal(("6f1e0c7a-1b2c-4d3e-8f90-123456789abc", null), (GitHubWebhook.Delivery("6F1E0C7A-1B2C-4D3E-8F90-123456789ABC"), GitHubWebhook.Delivery("../../x")));
    }

    // GitHub signs no timestamp, so a replay is refused by its delivery ID for the window, across relay restarts (a durable row).
    [Fact]
    public async Task A_delivery_is_accepted_once_within_the_window()
    {
        var table = new RoleSeatTestTable();
        var store = new TableReviewRecordStore(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        const string First = "11111111-1111-4111-8111-111111111111", Second = "22222222-2222-4222-8222-222222222222";
        Assert.Null(await store.SeenDeliveryAsync(First));
        Assert.Equal("duplicate", await store.SeenDeliveryAsync(First));
        var restarted = new TableReviewRecordStore(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        Assert.Equal("duplicate", await restarted.SeenDeliveryAsync(First));
        Assert.Equal("bad-request", await store.SeenDeliveryAsync("not-a-guid"));

        table.Now += TableReviewRecordStore.DeliveryWindow;
        Assert.Null(await store.SeenDeliveryAsync(Second));
        Assert.DoesNotContain(table.Rows.Keys, k => k.Row == "D~" + First); // pruned past the window
    }
}
