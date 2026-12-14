using System.Text.Json;
using Microsoft.Extensions.Configuration;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S2b-2 (Eng ruling Dec 14): review-read. Person devices and the active holder of a read-all seat (chief, quality) see every
// family; any other reader sees its own record and other families only as claimed or needed until it has written its own verdict.
public sealed class ReviewRecordReadTests
{
    const string Account = "account-a", HostA = "host-a", HostB = "host-b", HostQ = "host-q", GptReader = "reader-gpt", ClaudeReader = "reader-claude", Quality = "eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee";
    const string ActQ = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    static readonly string Head = new('d', 40);
    readonly RoleSeatTestTable seatTable = new(), reviewTable = new();
    readonly TableRoleSeatStore seats;
    readonly ReviewRecordIngress ingress;

    public ReviewRecordReadTests()
    {
        seats = new(new RoleSeatFence(seatTable, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        var store = new TableReviewRecordStore(new RoleSeatFence(reviewTable, [.. Enumerable.Range(2, 32).Select(i => (byte)i)]));
        HashSet<(string, string)> published = [(HostA, GptReader), (HostB, ClaudeReader), (HostQ, Quality), (HostB, Quality)];
        ingress = new(store, (account, device, session) => published.Contains((device, session)), (_, _, _) => Task.FromResult(true), (_, _) => Task.FromResult(false),
            (account, seat, ct) => seats.ActiveHolderHostAsync(account, seat, ct),
            [RoleSeatBackend.RoleSeatIdOf("chief"), RoleSeatBackend.RoleSeatIdOf("quality")]);
    }

    Task<JsonElement> Send(string device, string t, string? session, string family = "gpt", object? extra = null, string kind = "host")
    {
        var body = new Dictionary<string, object?> { ["t"] = t, ["id"] = 4, ["repository"] = "danswett/agent-bridge", ["pr"] = 7288, ["head"] = Head };
        if (t != "review-read") { body["family"] = family; }
        if (session is not null) { body["readerSession"] = session; }
        if (extra is not null) { foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) { body[p.Name] = p.Value; } }
        return ingress.HandleAsync(Account, device, kind, false, JsonSerializer.SerializeToElement(body));
    }

    static string Families(JsonElement read) => string.Join(" ", read.GetProperty("records").EnumerateArray().Select(r =>
        $"{r.GetProperty("family").GetString()}:{r.GetProperty("state").GetString()}:{(r.TryGetProperty("verdict", out var v) ? v.GetString() ?? "-" : "hidden")}"));

    async Task Write(string device, string session, string family, string verdict)
    {
        Assert.Null((await Send(device, "review-claim", session, family, new { model = "m" })).GetProperty("error").GetString());
        Assert.Null((await Send(device, "review-verdict", session, family, new { verdict })).GetProperty("error").GetString());
    }

    // Both orders: whoever writes first sees the other only as claimed until the other has written too; neither ever sees the
    // other's verdict before writing its own.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_reader_sees_another_familys_verdict_only_after_writing_its_own(bool gptFirst)
    {
        Assert.Null((await Send(HostA, "review-claim", GptReader, "gpt", new { model = "m" })).GetProperty("error").GetString());
        Assert.Null((await Send(HostB, "review-claim", ClaudeReader, "claude", new { model = "m" })).GetProperty("error").GetString());
        var (first, second) = gptFirst ? ((HostA, GptReader, "gpt"), (HostB, ClaudeReader, "claude")) : ((HostB, ClaudeReader, "claude"), (HostA, GptReader, "gpt"));
        Assert.Null((await Send(first.Item1, "review-verdict", first.Item2, first.Item3, new { verdict = "CLEAN" })).GetProperty("error").GetString());

        var other = Families(await Send(second.Item1, "review-read", second.Item2));
        Assert.Contains($"{first.Item3}:claimed:hidden", other);
        Assert.Contains($"{second.Item3}:claimed:-", other);
        Assert.Null((await Send(second.Item1, "review-verdict", second.Item2, second.Item3, new { verdict = "NOT CLEAN" })).GetProperty("error").GetString());
        Assert.Contains($"{first.Item3}:final:CLEAN", Families(await Send(second.Item1, "review-read", second.Item2)));
    }

    [Fact]
    public async Task A_person_device_and_the_active_quality_holder_read_every_family_and_a_lapsed_holder_reads_its_own_scope()
    {
        await Write(HostA, GptReader, "gpt", "CLEAN");
        Assert.Equal("gpt:final:CLEAN", Families(await Send("phone-1", "review-read", null, kind: "phone")));
        Assert.Equal("gpt:claimed", Families(await Send(HostQ, "review-read", Quality)).Replace(":hidden", ""));

        var seat = RoleSeatBackend.RoleSeatIdOf("quality");
        Assert.Null((await seats.OpenAsync(Account, seat, "quality")).Error);
        Assert.Null((await seats.ClaimAsync(Account, seat, 0, Quality, ActQ, HostQ)).Error);
        var read = await Send(HostQ, "review-read", Quality);
        Assert.Equal("gpt:final:CLEAN", Families(read));
        Assert.DoesNotContain(seat, read.GetRawText());
        Assert.DoesNotContain(HostA, read.GetRawText());
        // Another host publishing the holder's session ID is not the holder (review): own scope only.
        Assert.Equal("gpt:claimed:hidden", Families(await Send(HostB, "review-read", Quality)));

        // The holder must still hold the seat after the records are read: a lapse during the read gives own scope only.
        reviewTable.BeforeQuery = () => { reviewTable.BeforeQuery = null; seatTable.Now += TimeSpan.FromMinutes(5); return Task.CompletedTask; };
        Assert.Equal("gpt:claimed:hidden", Families(await Send(HostQ, "review-read", Quality)));
        Assert.Equal("gpt:claimed:hidden", Families(await Send(HostQ, "review-read", Quality))); // and after it
    }

    [Fact]
    public async Task Read_all_roles_hash_as_the_hosts_role_seat_id_and_a_malformed_setting_grants_nobody()
    {
        Assert.Equal(("049a0be9-ea33-48d6-8c5b-5c51b08602d0", "8e1608cf-3669-417e-8cea-24eca02acee2"), (RoleSeatBackend.RoleSeatIdOf("chief"), RoleSeatBackend.RoleSeatIdOf(" Quality ")));
        // Bound as the relay binds its options: a configured value replaces the default, never appends to it (review).
        IReadOnlyList<string> Seats(string? roles)
        {
            var settings = new Dictionary<string, string?> { ["Relay:TokenKey"] = Convert.ToBase64String(new byte[32]) };
            if (roles is not null) { settings["Relay:ReviewRecords:ReadAllRoles"] = roles; }
            var options = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(settings).Build().GetSection("Relay").Get<RelayOptions>()!;
            options.RoleSeats.Enabled = options.ReviewRecords.Enabled = true;
            options.RoleSeats.Table = new RoleSeatTestTable();
            options.ReviewRecords.Table = new RoleSeatTestTable();
            return new RoleSeatBackend(options).ReviewReadAllSeats;
        }
        Assert.Equal([RoleSeatBackend.RoleSeatIdOf("chief"), RoleSeatBackend.RoleSeatIdOf("quality")], Seats(null));
        Assert.Equal([RoleSeatBackend.RoleSeatIdOf("auditor")], Seats("auditor"));
        Assert.Empty(Seats(""));
        Assert.Empty(Seats("chief, not a role"));
    }
}
