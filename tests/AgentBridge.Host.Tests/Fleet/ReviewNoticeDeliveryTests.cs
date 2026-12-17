using System.Text.Json;
using AgentBridge.Host.Fleet;
using Xunit;

// S5c-2 (review-records.md S5): an owner notice is filed once per record in the bound session's mailbox, and the relay is told
// delivered, ended, or nothing while filing is unavailable; anything but the relay's identity-only push is dropped.
public sealed class ReviewNoticeDeliveryTests
{
    const string Head = "0123456789abcdef0123456789abcdef01234567";
    readonly List<(string Session, string Key, string Text)> filed = [];
    readonly List<JsonElement> acks = [];
    ReviewNoticeDelivery.Filing next = new("filed");

    ReviewNoticeDelivery Delivery(bool route = true) => new(route ? (session, key, text) => { filed.Add((session, key, text)); return next; } : null,
        (message, _) => { acks.Add(JsonSerializer.SerializeToElement(message(9))); return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(new { t = "review-result", id = 9 })); });

    static JsonElement Notice(string family = "gpt", string? extra = null, string head = Head, string verdict = "NOT CLEAN", string session = "session-a")
    {
        var body = new Dictionary<string, object> { ["t"] = "review-notice", ["notice"] = "n-" + family, ["repository"] = "danswett/agent-bridge", ["pr"] = 7336,
            ["head"] = head, ["family"] = family, ["verdict"] = verdict, ["session"] = session };
        if (extra is not null) { body[extra] = "x"; }
        return JsonSerializer.SerializeToElement(body);
    }

    [Fact]
    public async Task A_notice_is_filed_for_its_session_once_per_record_and_acknowledged_by_outcome()
    {
        var delivery = Delivery();
        await delivery.HandleAsync(Notice());
        var (session, key, text) = Assert.Single(filed);
        Assert.Equal("session-a", session);
        Assert.Equal($"review-notice|danswett/agent-bridge#7336|{Head}|gpt", key);
        Assert.Contains("NOT CLEAN", text);
        Assert.Contains($"agent-bridge-host review read --repo danswett/agent-bridge --pr 7336 --head {Head}", text);
        Assert.DoesNotContain("\n", text);
        Assert.Equal(("review-notice-ack", "n-gpt", "delivered"), (acks[0].GetProperty("t").GetString(), acks[0].GetProperty("notice").GetString(), acks[0].GetProperty("outcome").GetString()));

        await delivery.HandleAsync(Notice("claude"));
        Assert.NotEqual(filed[0].Key, filed[1].Key);                          // each family's record is its own notice

        next = new("known");
        await delivery.HandleAsync(Notice());
        Assert.Equal("delivered", acks[^1].GetProperty("outcome").GetString());
        next = new("ended");
        await delivery.HandleAsync(Notice());
        Assert.Equal("ended", acks[^1].GetProperty("outcome").GetString());
        next = new("unavailable", "notMailbox");
        var before = acks.Count;
        await delivery.HandleAsync(Notice());
        Assert.Equal(before, acks.Count);                                     // unacknowledged: the relay pushes it again
    }

    [Theory]
    [InlineData("summary", null, null, null)]
    [InlineData(null, "0123", null, null)]
    [InlineData(null, null, "CLEAN", null)]
    [InlineData(null, null, null, "host/session-a")]
    public async Task Anything_but_the_identity_only_push_is_dropped_unfiled_and_unanswered(string? extra, string? head, string? verdict, string? session)
    {
        await Delivery().HandleAsync(Notice(extra: extra, head: head ?? Head, verdict: verdict ?? "NOT CLEAN", session: session ?? "session-a"));
        Assert.Empty(filed);
        Assert.Empty(acks);
    }

    [Fact]
    public async Task Without_a_filing_route_nothing_is_asked_for_filed_or_acknowledged()
    {
        var delivery = Delivery(route: false);
        Assert.False(delivery.CanFile);
        await delivery.HandleAsync(Notice());
        Assert.Empty(acks);
    }
}
