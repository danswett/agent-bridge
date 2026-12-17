using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S5a (review-records.md S5, proposal A, dark): a pull request's owner binding, made by the owning session itself. An owner, past or
// present, is never one of the PR's readers, and a reader never becomes its owner; the answer never names another holder.
public sealed class ReviewOwnerTests
{
    const string Account = "account-a", HostA = "host-a", HostB = "host-b", Builder = "builder-1", Other = "builder-2", Reader = "reader-gpt", Chief = "chief-1";
    static readonly string Head = new('9', 40), Next = new('8', 40);
    readonly RoleSeatTestTable table = new();
    readonly TableReviewRecordStore store;
    readonly HashSet<(string, string)> published = [(HostA, Builder), (HostA, Reader), (HostA, Chief), (HostB, Other)];
    readonly ReviewRecordIngress ingress;
    bool chiefSeated = true;

    public ReviewOwnerTests()
    {
        store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        ingress = new(store, (_, device, session) => published.Contains((device, session)), (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(false),
            (_, seat, _) => Task.FromResult<(string, int, string)?>(seat == "seat-chief" && chiefSeated ? (Chief, 1, HostA) : null), ["seat-chief"]);
    }

    Task<JsonElement> Send(string device, string t, string session, object? extra = null, int pr = 7336)
    {
        var body = new Dictionary<string, object?> { ["t"] = t, ["id"] = 3, ["repository"] = "danswett/agent-bridge", ["pr"] = pr, ["readerSession"] = session };
        if (extra is not null) { foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) { body[p.Name] = p.Value; } }
        return ingress.HandleAsync(Account, device, "host", false, JsonSerializer.SerializeToElement(body));
    }

    Task<JsonElement> Claim(string device, string session, string head, string family = "gpt", bool handover = false) =>
        Send(device, "review-claim", session, handover ? new { head, family, model = "m", handover = true } : new { head, family, model = "m" });

    static string? Error(JsonElement r) => r.GetProperty("error").GetString();
    static long Generation(JsonElement r) => r.GetProperty("owner").GetProperty("generation").GetInt64();

    [Fact]
    public async Task The_first_bind_wins_until_released_or_expired_and_a_new_holder_takes_a_new_generation()
    {
        var bound = await Send(HostA, "review-owner", Builder);
        Assert.Equal((1L, true), (Generation(bound), bound.GetProperty("owner").GetProperty("bound").GetBoolean()));
        Assert.False(bound.GetProperty("owner").TryGetProperty("holder", out _));
        Assert.Equal("held", Error(await Send(HostB, "review-owner", Other)));
        Assert.Equal(1, Generation(await Send(HostA, "review-owner", Builder)));      // a renewal keeps the generation
        Assert.Equal("stale", Error(await Send(HostB, "review-owner-release", Other)));
        Assert.Null(Error(await Send(HostA, "review-owner-release", Builder)));
        Assert.Equal(2, Generation(await Send(HostB, "review-owner", Other)));
        table.Now += TableReviewRecordStore.OwnerFor;
        Assert.Equal(3, Generation(await Send(HostA, "review-owner", Builder)));      // the other's binding expired
        Assert.Equal("not-allowed", Error(await Send(HostB, "review-owner", "unpublished")));
    }

    [Fact]
    public async Task An_owner_past_or_present_is_never_a_reader_and_a_reader_never_an_owner()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        Assert.Equal("conflict", Error(await Claim(HostA, Builder, Head)));
        Assert.Null(Error(await Send(HostA, "review-owner-release", Builder)));
        Assert.Equal("conflict", Error(await Claim(HostA, Builder, Next, "claude")));   // history outlives release, at any head

        Assert.Null(Error(await Claim(HostA, Reader, Head)));
        Assert.Null(Error(await Send(HostA, "review-release", Reader, new { head = Head, family = "gpt" })));
        Assert.Equal("conflict", Error(await Send(HostA, "review-owner", Reader)));     // once a reader, never the owner

        // A coordinator's pending claim is not a read, but the reader it hands to is, and an owner cannot be handed one.
        Assert.Null(Error(await Claim(HostA, Chief, Next, handover: true)));
        Assert.Null(Error(await Send(HostA, "review-owner", Chief)));
        Assert.Equal("conflict", Error(await Send(HostA, "review-handover", Chief, new { head = Next, family = "gpt", toSession = Builder })));
        Assert.Null(Error(await Send(HostA, "review-owner", Builder, pr: 1)));            // another PR is its own binding
    }

    [Fact]
    public async Task A_read_all_seat_holder_may_release_a_gone_holders_binding_and_an_unreadable_owner_row_fails_closed()
    {
        Assert.Null(Error(await Send(HostB, "review-owner", Other)));
        Assert.Equal("held", Error(await Send(HostA, "review-owner-release", Chief)));   // the holder is live
        published.Remove((HostB, Other));
        var raced = false;
        table.BeforeSubmit = () =>
        {
            if (raced) { return Task.CompletedTask; }
            raced = true;
            foreach (var row in table.Rows.Values) { row.ETag = new Azure.ETag("raced"); }
            published.Add((HostB, Other));                                              // back before the next attempt
            return Task.CompletedTask;
        };
        Assert.Equal("held", Error(await Send(HostA, "review-owner-release", Chief)));
        published.Remove((HostB, Other));
        var released = await Send(HostA, "review-owner-release", Chief);
        Assert.Null(Error(released));
        Assert.False(released.GetProperty("owner").GetProperty("bound").GetBoolean());
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));

        table.Rows.Values.Single(e => e.RowKey.StartsWith("O~", StringComparison.Ordinal))["generation"] = -5L;
        Assert.Equal("unavailable", Error(await Claim(HostA, Reader, Head)));
        Assert.Equal("unavailable", Error(await Send(HostA, "review-owner", Builder)));
        // A read is not refused by it: it only gets no owner view (S5b-2).
        Assert.Null(Error(await Send(HostA, "review-read", Builder, new { head = Head })));
    }
    // Review fixes: the read-all seat is asked in every fenced attempt, and a refusal still commits an expiry it saw.
    [Fact]
    public async Task A_seat_lost_between_attempts_releases_nothing_and_a_refusal_keeps_what_it_saw_expire()
    {
        Assert.Null(Error(await Send(HostB, "review-owner", Other)));
        published.Remove((HostB, Other));                                               // gone, so only the lost seat refuses
        table.BeforeSubmit = () =>
        {
            foreach (var row in table.Rows.Values) { row.ETag = new Azure.ETag("raced"); }
            chiefSeated = false;
            return Task.CompletedTask;
        };
        Assert.Equal("stale", Error(await Send(HostA, "review-owner-release", Chief)));
        published.Add((HostB, Other));
        Assert.Equal("held", Error(await Send(HostA, "review-owner", Builder)));

        // A reader's lapsed claim, refused to an owner, stays lapsed when the store's clock steps back.
        Assert.Null(Error(await Claim(HostA, Reader, Head)));
        table.Now += TableReviewRecordStore.Lease;
        Assert.Equal("conflict", Error(await Claim(HostB, Other, Head)));
        table.Now -= TimeSpan.FromSeconds(1);
        Assert.Equal("stale", Error(await Send(HostA, "review-verdict", Reader, new { head = Head, family = "gpt", verdict = "CLEAN" })));

        // An owner binding seen expired by a refused release stays expired too.
        table.Now += TableReviewRecordStore.OwnerFor + TimeSpan.FromSeconds(1);
        Assert.Equal("stale", Error(await Send(HostA, "review-owner-release", Builder)));
        table.Now -= TableReviewRecordStore.Lease + TimeSpan.FromSeconds(2);           // back before the binding's expiry
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
    }

    // S5b-2 (Engineering's S5 ruling): the owner view. The bound owner reads each final record's verdict and summary at a head of its own
    // PR, and nothing of an open claim beyond claimed, nor any reader's model or session; released, expired or another session, it is gone.
    [Fact]
    public async Task The_bound_owner_reads_final_verdicts_and_summaries_of_its_own_pr_only()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        Assert.Null(Error(await Claim(HostA, Reader, Head)));
        Assert.Null(Error(await Send(HostA, "review-verdict", Reader, new { head = Head, family = "gpt", verdict = "NOT CLEAN", summary = "P1: the fence" })));
        Assert.Null(Error(await Claim(HostB, Other, Head, "claude")));

        JsonElement[] Records(JsonElement r) => [.. r.GetProperty("records").EnumerateArray()];
        var mine = Records(await Send(HostA, "review-read", Builder, new { head = Head }));
        var gpt = mine.Single(r => r.GetProperty("family").GetString() == "gpt");
        Assert.Equal(("final", "NOT CLEAN", "P1: the fence"), (gpt.GetProperty("state").GetString(), gpt.GetProperty("verdict").GetString(), gpt.GetProperty("summary").GetString()));
        Assert.Equal(["family", "state", "verdict", "summary", "writtenAt"], gpt.EnumerateObject().Select(p => p.Name));
        var claude = mine.Single(r => r.GetProperty("family").GetString() == "claude");
        Assert.Equal(["family", "state"], claude.EnumerateObject().Select(p => p.Name));

        // Not the owner: another session on the same host sees no verdict; nor does the owner once expired or released.
        static bool Hidden(JsonElement[] records) => records.All(r => !r.TryGetProperty("summary", out _));
        published.Add((HostA, "builder-3"));
        Assert.True(Hidden(Records(await Send(HostA, "review-read", "builder-3", new { head = Head }))));
        table.Now += TableReviewRecordStore.OwnerFor;
        Assert.True(Hidden(Records(await Send(HostA, "review-read", Builder, new { head = Head }))));
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        Assert.False(Hidden(Records(await Send(HostA, "review-read", Builder, new { head = Head }))));
        Assert.Null(Error(await Send(HostA, "review-owner-release", Builder)));
        Assert.True(Hidden(Records(await Send(HostA, "review-read", Builder, new { head = Head }))));
    }

    Azure.Data.Tables.TableEntity OwnerRow() => table.Rows.Values.Single(e => e.RowKey.StartsWith("O~", StringComparison.Ordinal));
    void DropOwnerRow() => table.Rows.Remove(table.Rows.Single(r => r.Key.Row.StartsWith("O~", StringComparison.Ordinal)).Key);

    // Review fix (P1): readers from before the owner row existed still count, and a verdict's writer is checked as a reader.
    [Fact]
    public async Task Readers_without_an_owner_row_and_a_verdicts_writer_are_never_owners()
    {
        Assert.Null(Error(await Claim(HostA, Reader, Head)));
        DropOwnerRow();                                                                   // as written before S5a
        Assert.Equal("conflict", Error(await Send(HostA, "review-owner", Reader)));       // a live claim
        Assert.Null(Error(await Send(HostA, "review-verdict", Reader, new { head = Head, family = "gpt", verdict = "CLEAN" })));
        DropOwnerRow();
        Assert.Equal("conflict", Error(await Send(HostA, "review-owner", Reader)));       // a written verdict

        // A holder the owner history names cannot finish a read it held.
        Assert.Null(Error(await Claim(HostA, Builder, Next, "claude")));
        var owner = OwnerRow();
        owner["history"] = HostA + "/" + Builder;
        owner["readers"] = HostA + "/" + Reader;
        Assert.Equal("conflict", Error(await Send(HostA, "review-verdict", Builder, new { head = Next, family = "claude", verdict = "CLEAN" })));
    }

    // Review fix (P2): a refused claim commits the owner binding it saw expire.
    [Fact]
    public async Task A_refused_claim_keeps_an_owner_binding_it_saw_expire()
    {
        Assert.Null(Error(await Send(HostA, "review-owner", Builder)));
        table.Now += TableReviewRecordStore.OwnerFor;
        Assert.Equal("conflict", Error(await Claim(HostA, Builder, Head)));
        table.Now -= TimeSpan.FromSeconds(1);
        Assert.Equal(2, Generation(await Send(HostB, "review-owner", Other)));

        // And a refusal the record itself decides (final) too.
        Assert.Null(Error(await Claim(HostA, Reader, Next)));
        Assert.Null(Error(await Send(HostA, "review-verdict", Reader, new { head = Next, family = "gpt", verdict = "CLEAN" })));
        table.Now += TableReviewRecordStore.OwnerFor + TimeSpan.FromSeconds(1);   // the store clock trails the fence by the second rewound above
        Assert.Equal("final", Error(await Claim(HostA, Chief, Next)));
        table.Now -= TimeSpan.FromSeconds(1);
        Assert.Equal(3, Generation(await Send(HostA, "review-owner", Builder)));
    }
}