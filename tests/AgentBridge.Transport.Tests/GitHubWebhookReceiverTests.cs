using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S3b (review-records.md; Eng rulings Dec 14): one webhook delivery. Bad signatures are 401; everything else is acknowledged, and
// only a verified, new, mapped, rate-allowed pull-request head writes a review-needed marker and pushes a hint.
public sealed class GitHubWebhookReceiverTests
{
    const string Secret = "webhook-secret", Account = "account-a";
    static readonly string Head = new('f', 40);
    readonly RoleSeatTestTable table = new();
    readonly TableReviewRecordStore store;
    readonly List<(string Account, GitHubWebhook.Hint Hint)> pushed = [];
    readonly GitHubWebhookReceiver receiver;
    // A fixed minute, so the rate window never straddles a boundary mid-test.
    readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 14, 9, 0, 5, TimeSpan.Zero));

    public GitHubWebhookReceiverTests()
    {
        store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        receiver = new(Secret, "42:danswett/agent-bridge=account-a; nonsense; 7:no-slash=x", store, (a, h) => { pushed.Add((a, h)); return Task.CompletedTask; }, clock);
    }

    static byte[] Body(string repository = "danswett/agent-bridge", int pr = 7293, string? head = null) => JsonSerializer.SerializeToUtf8Bytes(new
    {
        action = "synchronize", installation = new { id = 42 }, repository = new { full_name = repository },
        pull_request = new { number = pr, draft = false, head = new { sha = head ?? Head } },
    });

    static string Sign(byte[] body) => "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(Secret), body));

    Task<int> Receive(byte[] body, string delivery, string gitHubEvent = "pull_request", string? signature = null) =>
        receiver.ReceiveAsync(gitHubEvent, delivery, signature ?? Sign(body), body);

    static string Delivery(int i) => $"00000000-0000-4000-8000-{i:x12}";

    [Fact]
    public async Task A_verified_mapped_head_is_marked_needed_and_hinted_once()
    {
        var body = Body();
        Assert.Equal(401, await Receive(body, Delivery(1), signature: "sha256=" + new string('0', 64)));
        Assert.Equal(413, await receiver.ReceiveAsync("pull_request", Delivery(1), null, new byte[GitHubWebhook.MaxBody + 1]));
        Assert.Empty(pushed);

        Assert.Equal(202, await Receive(body, Delivery(1)));
        var (account, hint) = Assert.Single(pushed);
        Assert.Equal((Account, "danswett/agent-bridge", 7293, Head), (account, hint.Repository, hint.Pr, hint.Head));
        Assert.Single(table.Rows.Keys, k => k.Row.StartsWith("N~", StringComparison.Ordinal));
        // A replayed delivery is acknowledged and does nothing.
        Assert.Equal(202, await Receive(body, Delivery(1)));
        Assert.Single(pushed);
    }

    [Fact]
    public async Task Unmapped_other_events_and_bad_delivery_ids_are_acknowledged_and_dropped()
    {
        Assert.Equal(202, await Receive(Body("danswett/other"), Delivery(2)));
        Assert.Equal(202, await Receive(Body(), Delivery(3), gitHubEvent: "ping"));
        Assert.Equal(202, await Receive(Body(), "not-a-guid"));
        Assert.Empty(pushed);
        Assert.DoesNotContain(table.Rows.Keys, k => k.Row.StartsWith("N~", StringComparison.Ordinal));
        Assert.Equal([(42L, "danswett/agent-bridge")], GitHubWebhookReceiver.Installations("42:danswett/agent-bridge=account-a; nonsense; 7:no-slash=x; x:a/b=c").Keys.Select(k => (k.Item1, k.Item2)));
    }

    [Fact]
    public async Task A_repository_flooding_past_its_rate_cap_is_dropped_within_the_minute()
    {
        for (var i = 0; i < GitHubWebhookReceiver.RepoPerMinute + 5; i++) { Assert.Equal(202, await Receive(Body(pr: 1 + i), Delivery(100 + i))); }
        Assert.Equal(GitHubWebhookReceiver.RepoPerMinute, pushed.Count);
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(202, await Receive(Body(pr: 999), Delivery(999)));
        Assert.Equal(GitHubWebhookReceiver.RepoPerMinute + 1, pushed.Count); // a new minute allows it again
    }
    // Retention rides the webhook: the first delivery for an account starts a pass, the next within the hour does not.
    [Fact]
    public async Task A_delivery_starts_at_most_one_retention_pass_an_hour()
    {
        Assert.Null(await store.MarkNeededAsync(Account, "danswett/agent-bridge", 1, new string('e', 40)));
        table.Now += TableReviewRecordStore.NeededFor;
        Assert.Equal(202, await Receive(Body(), Delivery(20)));
        await receiver.LastPrune!;
        Assert.DoesNotContain(table.Rows.Values, e => e.GetInt32("pr") == 1);
        var first = receiver.LastPrune;
        Assert.Equal(202, await Receive(Body(pr: 2), Delivery(21)));
        Assert.Same(first, receiver.LastPrune);
        clock.Advance(TableReviewRecordStore.PruneEvery);
        Assert.Equal(202, await Receive(Body(pr: 3), Delivery(22)));
        Assert.NotSame(first, receiver.LastPrune);
    }
}