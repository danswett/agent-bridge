using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// S2b-1: review-record writes come only from the reader's own host, for a reader session it publishes; the holder is derived from
// the socket and the session, and kill and revocation refuse every write.
public sealed class ReviewRecordIngressTests
{
    const string Account = "account-a", HostA = "host-a", HostB = "host-b", Session = "reader-1", Other = "reader-2";
    static readonly string Head = new('c', 40);
    readonly RoleSeatTestTable table = new();
    readonly TableReviewRecordStore store;
    readonly HashSet<(string Device, string Session)> published = [(HostA, Session), (HostA, Other), (HostB, Other)];
    readonly HashSet<string> removed = [];
    bool killed;
    readonly ReviewRecordIngress ingress;

    public ReviewRecordIngressTests()
    {
        store = new(new RoleSeatFence(table, [.. Enumerable.Range(1, 32).Select(i => (byte)i)]));
        ingress = new(store, (account, device, session) => account == Account && published.Contains((device, session)),
            (account, device, _) => Task.FromResult(account == Account && !removed.Contains(device)), (_, _) => Task.FromResult(killed));
    }

    Task<JsonElement> Send(string device, string t, string session = Session, string family = "gpt", object? extra = null, string kind = "host")
    {
        var body = new Dictionary<string, object?> { ["t"] = t, ["id"] = 3, ["repository"] = "danswett/agent-bridge", ["pr"] = 7286, ["head"] = Head, ["family"] = family, ["readerSession"] = session };
        if (extra is not null) { foreach (var p in JsonSerializer.SerializeToElement(extra).EnumerateObject()) { body[p.Name] = p.Value; } }
        return ingress.HandleAsync(Account, device, kind, false, JsonSerializer.SerializeToElement(body));
    }

    static string? Error(JsonElement r) => r.GetProperty("error").GetString();

    // gpt #7288 P2: a summary that cannot be decoded is refused, never stored as absent on a final verdict.
    [Fact]
    public async Task An_undecodable_summary_is_refused_and_the_record_stays_open()
    {
        Assert.Null(Error(await Send(HostA, "review-claim", extra: new { model = "gpt-6.1-sol" })));
        var raw = JsonDocument.Parse($$"""{"t":"review-verdict","id":3,"repository":"danswett/agent-bridge","pr":7286,"head":"{{Head}}","family":"gpt","readerSession":"{{Session}}","verdict":"NOT CLEAN","summary":"\uD800"}""").RootElement;
        Assert.Equal("bad-request", Error(await ingress.HandleAsync(Account, HostA, "host", false, raw)));
        Assert.Null(Error(await Send(HostA, "review-verdict", extra: new { verdict = "NOT CLEAN", summary = "P1: decodable" })));
    }

    Task<JsonElement> Claim(string device, string session = Session, string family = "gpt") => Send(device, "review-claim", session, family, new { model = "gpt-6.1-sol" });

    [Fact]
    public async Task Only_the_readers_host_claims_and_writes_and_the_holder_is_the_socket_and_session()
    {
        Assert.Equal("not-allowed", Error(await Claim(HostB, Session))); // host-b does not publish reader-1
        Assert.Null(Error(await Claim(HostA)));
        Assert.Equal("held", Error(await Claim(HostB, Other)));
        // Another reader session on the same host is another holder.
        Assert.Equal("stale", Error(await Send(HostA, "review-verdict", Other, extra: new { verdict = "CLEAN" })));
        var written = await Send(HostA, "review-verdict", extra: new { verdict = "NOT CLEAN", summary = "P1 at line 12." });
        Assert.Equal(("NOT CLEAN", JsonValueKind.String), (written.GetProperty("record").GetProperty("verdict").GetString(), written.GetProperty("record").GetProperty("writtenAt").ValueKind));
        Assert.DoesNotContain(HostA, written.GetRawText());
        Assert.Equal("final", Error(await Send(HostA, "review-verdict", extra: new { verdict = "CLEAN" })));
        // One reader never reads both families at a head: having written gpt, it may not claim claude (review).
        Assert.Equal("conflict", Error(await Claim(HostA, family: "claude")));
        Assert.Null(Error(await Claim(HostB, Other, family: "claude")));
    }

    // Review records are fenced by the account kill on the seat fence, so they cannot run without seats.
    [Fact]
    public void Review_records_need_role_seats()
    {
        var options = new RelayOptions { TokenKey = Convert.ToBase64String(new byte[32]), ReviewRecords = { Enabled = true, Table = new RoleSeatTestTable() } };
        Assert.Contains("needs Relay:RoleSeats", Assert.Throws<InvalidOperationException>(() => new RoleSeatBackend(options)).Message);
        options.RoleSeats.Enabled = true;
        options.RoleSeats.Table = new RoleSeatTestTable();
        Assert.NotNull(new RoleSeatBackend(options).Reviews);
    }

    [Fact]
    public async Task Person_pending_malformed_revoked_and_killed_writes_are_refused()
    {
        Assert.Equal("not-allowed", Error(await Send(HostA, "review-claim", kind: "phone", extra: new { model = "m" })));
        Assert.Equal("needs-device-approval", Error(await ingress.HandleAsync(Account, HostA, "host", true, JsonSerializer.SerializeToElement(new { t = "review-claim", id = 3 }))));
        Assert.Equal("bad-request", Error(await Claim(HostA, family: "sonnet")));
        Assert.Equal("bad-request", Error(await Claim(HostA, session: "a/b")));
        Assert.Equal("bad-request", Error(await Send(HostA, "review-claim", extra: new { model = "m", extra = 1 })));
        Assert.Null(Error(await Claim(HostA)));
        Assert.Equal("bad-request", Error(await Send(HostA, "review-verdict", extra: new { verdict = "CLEAN", summary = 5 })));

        killed = true;
        Assert.Equal("not-allowed", Error(await Send(HostA, "review-verdict", extra: new { verdict = "CLEAN" })));
        killed = false;
        removed.Add(HostA);
        Assert.Equal("not-allowed", Error(await Send(HostA, "review-verdict", extra: new { verdict = "CLEAN" })));
        removed.Clear();
        published.Remove((HostA, Session));
        Assert.Equal("not-allowed", Error(await Send(HostA, "review-release")));
        Assert.Null((await store.ReadAsync(Account, "danswett/agent-bridge", 7286, Head)).Records!.Single().Verdict);
    }
}
