using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S4a-1 (Eng ruling Dec 14): the coordinator claims a family's record, marked pending handover, and can never write the verdict;
// the same host hands the live claim once, without extending its lease, to the reader session it launched for that family.
public sealed class ReviewHandoverTests
{
    const string Account = "account-a", HostA = "host-a", HostB = "host-b", Coordinator = "chief-1", Reader = "reader-gpt", Other = "reader-claude";
    static readonly string Head = new('9', 40);
    readonly RoleSeatTestTable table = new();
    readonly TableReviewRecordStore store;
    readonly HashSet<(string, string)> published = [(HostA, Coordinator), (HostA, Reader), (HostA, Other), (HostB, Coordinator), (HostB, Reader)];
    readonly ReviewRecordIngress ingress;

    public ReviewHandoverTests()
    {
        store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        ingress = new(store, (account, device, session) => published.Contains((device, session)), (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(false));
    }

    Task<JsonElement> Send(string device, string t, string session, string family = "gpt", object? extra = null)
    {
        var body = new Dictionary<string, object?> { ["t"] = t, ["id"] = 5, ["repository"] = "danswett/agent-bridge", ["pr"] = 7298, ["head"] = Head, ["family"] = family, ["readerSession"] = session };
        if (extra is not null) { foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) { body[p.Name] = p.Value; } }
        return ingress.HandleAsync(Account, device, "host", false, JsonSerializer.SerializeToElement(body));
    }

    static string? Error(JsonElement r) => r.GetProperty("error").GetString();

    Task<JsonElement> Handover(string device, string to, string from = Coordinator, string family = "gpt") => Send(device, "review-handover", from, family, new { toSession = to });

    [Fact]
    public async Task The_coordinators_claim_is_handed_once_to_the_same_hosts_reader_which_alone_may_then_write()
    {
        var claim = await Send(HostA, "review-claim", Coordinator, extra: new { model = "gpt-6.1-sol", handover = true });
        var leaseEnds = claim.GetProperty("record").GetProperty("leaseEnds").GetDateTimeOffset();
        Assert.True(claim.GetProperty("record").GetProperty("pendingHandover").GetBoolean());
        Assert.Equal("handover-pending", Error(await Send(HostA, "review-verdict", Coordinator, extra: new { verdict = "CLEAN" })));
        var renewed = await Send(HostA, "review-claim", Coordinator, extra: new { model = "gpt-6.1-sol" }); // a plain renewal keeps the mark
        Assert.True(renewed.GetProperty("record").GetProperty("pendingHandover").GetBoolean());
        leaseEnds = renewed.GetProperty("record").GetProperty("leaseEnds").GetDateTimeOffset();

        Assert.Equal("stale", Error(await Handover(HostB, Reader)));           // another host's same-named session is not the holder
        Assert.Equal("not-allowed", Error(await Handover(HostA, "unpublished"))); // the reader must be one this host publishes
        table.Now += TimeSpan.FromMinutes(1);
        var handed = await Handover(HostA, Reader);
        Assert.Null(Error(handed));
        Assert.Equal((false, leaseEnds), (handed.GetProperty("record").GetProperty("pendingHandover").GetBoolean(), handed.GetProperty("record").GetProperty("leaseEnds").GetDateTimeOffset()));
        Assert.Equal("stale", Error(await Handover(HostA, Other)));            // once per claim
        Assert.Equal("stale", Error(await Send(HostA, "review-verdict", Coordinator, extra: new { verdict = "CLEAN" })));
        Assert.Null(Error(await Send(HostA, "review-verdict", Reader, extra: new { verdict = "NOT CLEAN" })));
    }

    [Fact]
    public async Task A_lapsed_or_released_coordinator_claim_hands_nothing_and_a_reader_of_another_family_cannot_take_it()
    {
        Assert.Null(Error(await Send(HostA, "review-claim", Other, "claude", new { model = "m" })));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, extra: new { model = "m", handover = true })));
        Assert.Equal("conflict", Error(await Handover(HostA, Other)));           // the two families' reads stay independent
        Assert.Null(Error(await Send(HostA, "review-release", Coordinator)));
        Assert.Equal("stale", Error(await Handover(HostA, Reader)));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, extra: new { model = "m", handover = true })));
        table.Now += TableReviewRecordStore.Lease;
        Assert.Equal("stale", Error(await Handover(HostA, Reader)));
        Assert.Equal("bad-request", Error(await Send(HostA, "review-claim", Reader, extra: new { model = "m", handover = "yes" })));
        Assert.Null(Error(await Send(HostA, "review-claim", Reader, extra: new { model = "m" })));
        Assert.Equal("stale", Error(await Handover(HostA, Coordinator, from: Reader))); // a reader's own claim is never handed on
    }

    [Fact]
    public async Task One_coordinator_claims_every_family_at_a_head_and_hands_each_to_its_own_reader()
    {
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, extra: new { model = "m", handover = true })));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, "claude", new { model = "m", handover = true })));
        Assert.Null(Error(await Handover(HostA, Reader)));
        Assert.Equal("conflict", Error(await Handover(HostA, Reader, family: "claude"))); // the reader's read stays one family
        Assert.Null(Error(await Handover(HostA, Other, family: "claude")));
        Assert.Null(Error(await Send(HostA, "review-verdict", Reader, extra: new { verdict = "CLEAN" })));
        Assert.Null(Error(await Send(HostA, "review-verdict", Other, "claude", new { verdict = "CLEAN" })));
    }

    [Fact]
    public async Task A_pending_coordinator_claim_does_not_stop_its_session_reading_another_family()
    {
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, extra: new { model = "m", handover = true })));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, "claude", new { model = "m" })));
        Assert.Null(Error(await Send(HostA, "review-release", Coordinator)));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, extra: new { model = "m", handover = true }))); // and the reverse
    }

    [Fact]
    public async Task Handover_rechecks_both_sessions_on_every_attempt_and_never_goes_to_a_reader_that_wrote_another_family()
    {
        Assert.Null(Error(await Send(HostA, "review-claim", Other, "claude", new { model = "m" })));
        Assert.Null(Error(await Send(HostA, "review-verdict", Other, "claude", new { verdict = "CLEAN" })));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, extra: new { model = "m", handover = true })));
        Assert.Equal("conflict", Error(await Handover(HostA, Other)));
        // A racing writer moves every ETag, and the reader's session ends before the retry.
        table.BeforeSubmit = () =>
        {
            foreach (var row in table.Rows.Values) { row.ETag = new Azure.ETag("raced"); }
            published.Remove((HostA, Reader));
            return Task.CompletedTask;
        };
        Assert.Equal("not-allowed", Error(await Handover(HostA, Reader)));
        published.Add((HostA, Reader));
        Assert.Equal("handover-pending", Error(await Send(HostA, "review-verdict", Coordinator, extra: new { verdict = "CLEAN" })));
    }

    [Fact]
    public async Task A_row_from_before_handover_reads_as_a_plain_claim_and_a_pending_mark_without_a_holder_is_unreadable()
    {
        Assert.Null(Error(await Send(HostA, "review-claim", Reader, extra: new { model = "m" })));
        var row = table.Rows.Values.Single(r => r.GetString("family") == "gpt");
        row.Remove("pendingHandover");
        Assert.Null(Error(await Send(HostA, "review-verdict", Reader, extra: new { verdict = "CLEAN" })));
        Assert.Null(Error(await Send(HostA, "review-claim", Coordinator, "claude", new { model = "m", handover = true })));
        Assert.Null(Error(await Send(HostA, "review-release", Coordinator, "claude")));
        var released = table.Rows.Values.Single(r => r.GetString("family") == "claude");
        released["pendingHandover"] = true;
        Assert.Equal("unavailable", Error(await Send(HostA, "review-claim", Other, "claude", new { model = "m" })));
    }
}
