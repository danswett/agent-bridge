using System.Text.Json;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// The roleSeatsV1 messages (roster-seats-phase1.md "Wire" and "Visibility"): admission, device kinds, strict members.
public sealed class RoleSeatIngressTests
{
    const string Account = "account-a", Seat = "11111111-1111-4111-8111-111111111111";
    const string A = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", ActA = "cccccccc-cccc-4ccc-8ccc-cccccccccccc";
    readonly RoleSeatTestTable table = new();
    readonly RoleSeatIngress ingress;
    readonly HashSet<(string Device, string Session)> published = [("host-a", A)];
    readonly HashSet<string> removed = [];
    readonly TableRoleSeatStore store;

    public RoleSeatIngressTests()
    {
        store = new(new RoleSeatFence(table, new byte[32]));
        ingress = new(store, (account, device, session) => account == Account && published.Contains((device, session)),
            (account, device, _) => Task.FromResult(account == Account && !removed.Contains(device)));
    }

    static long next;
    static JsonElement Message(string t, object? fields = null)
    {
        var m = JsonSerializer.SerializeToNode(fields ?? new { })!.AsObject();
        m["t"] = t; m["id"] = ++next;
        return JsonSerializer.SerializeToElement(m);
    }

    Task<JsonElement> Send(string kind, JsonElement message, string device = "host-a", bool pending = false) =>
        ingress.HandleAsync(Account, device, kind, pending, message);

    static string? Error(JsonElement reply) => reply.GetProperty("error").ValueKind == JsonValueKind.Null ? null : reply.GetProperty("error").GetString();

    JsonElement Claim(int epoch, string session = A) => Message("seat-claim", new { roleId = Seat, epoch, holderSessionId = session, activationId = ActA });

    [Fact]
    public async Task A_person_opens_a_host_claims_renews_and_ends_and_every_reader_sees_only_seat_state()
    {
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        var claimed = await Send("host", Claim(0));
        Assert.Null(Error(claimed));
        Assert.Equal(("active", 1), (claimed.GetProperty("seat").GetProperty("binding").GetProperty("state").GetString(),
            claimed.GetProperty("seat").GetProperty("holderEpoch").GetInt32()));
        Assert.Null(Error(await Send("host", Message("seat-renew", new { roleId = Seat, epoch = 1, holderSessionId = A, activationId = ActA }))));
        var read = await Send("app", Message("seat-read", new { roleId = Seat }), device: "laptop");
        Assert.Equal(A, read.GetProperty("seat").GetProperty("binding").GetProperty("holderSessionId").GetString());
        Assert.DoesNotContain("host-a", read.GetRawText());
        Assert.Null(Error(await Send("host", Message("seat-end", new { roleId = Seat, epoch = 1, holderSessionId = A, activationId = ActA }))));
        var after = await Send("app", Message("seat-read", new { roleClass = "builder" }), device: "laptop");
        Assert.Equal("noHolder", Assert.Single(after.GetProperty("seats").EnumerateArray()).GetProperty("binding").GetProperty("state").GetString());
    }

    [Fact]
    public async Task Pending_devices_wrong_kinds_and_foreign_sessions_are_refused_before_any_effect()
    {
        Assert.Equal("needs-device-approval", Error(await Send("pwa", Message("seat-read"), pending: true)));
        // Hosts open catalog seats at launch (owner, Dec 12); closing stays a person action.
        Assert.Equal("not-allowed", Error(await Send("host", Message("seat-close", new { roleId = Seat, final = false }))));
        Assert.Null(Error(await Send("host", Message("seat-open", new { roleId = Seat, roleClass = "builder" }))));
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        Assert.Equal("not-allowed", Error(await Send("pwa", Claim(0), device: "phone-1")));
        Assert.Equal("needs-device-approval", Error(await Send("host", Claim(0), pending: true)));
        // A host claims only for a session it publishes.
        Assert.Equal("not-allowed", Error(await Send("host", Claim(0), device: "host-b")));
        Assert.Equal("not-allowed", Error(await Send("host", Claim(0, "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"))));
        Assert.Equal("not-allowed", Error(await Send("app", Message("seat-kill", new { killEpoch = 1 }), device: "laptop")));
        Assert.Equal("not-allowed", Error(await Send("host", Message("seat-unkill"))));
        Assert.Equal(0, (await Send("app", Message("seat-read", new { roleId = Seat }), device: "laptop")).GetProperty("seat").GetProperty("holderEpoch").GetInt32());
    }

    [Theory]
    [InlineData("""{"t":"seat-claim","id":1,"roleId":"11111111-1111-4111-8111-111111111111","epoch":0,"holderSessionId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","activationId":"cccccccc-cccc-4ccc-8ccc-cccccccccccc","hostDevice":"x"}""")]
    [InlineData("""{"t":"seat-claim","id":1,"roleId":"11111111-1111-4111-8111-111111111111","holderSessionId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","activationId":"cccccccc-cccc-4ccc-8ccc-cccccccccccc"}""")]
    [InlineData("""{"t":"seat-claim","id":0,"roleId":"11111111-1111-4111-8111-111111111111","epoch":0,"holderSessionId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","activationId":"cccccccc-cccc-4ccc-8ccc-cccccccccccc"}""")]
    [InlineData("""{"t":"seat-claim","id":1,"id":2,"roleId":"11111111-1111-4111-8111-111111111111","epoch":0,"holderSessionId":"aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa","activationId":"cccccccc-cccc-4ccc-8ccc-cccccccccccc"}""")]
    [InlineData("""{"t":"seat-teleport","id":1}""")]
    [InlineData("""{"t":"seat-read","id":1,"roleId":123}""")]
    [InlineData("""{"t":"seat-read","id":1,"roleClass":false}""")]
    [InlineData("""{"t":"seat-read","id":1,"\uD800":0}""")]
    [InlineData("""{"t":"seat-read","id":1,"roleId":"11111111-1111-4111-8111-111111111111","roleClass":"builder"}""")]
    [InlineData("""{"t":"seat-kill","id":1,"killEpoch":"1"}""")]
    public async Task Unlisted_missing_duplicate_or_mistyped_members_are_bad_requests(string json)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("bad-request", Error(await Send("host", doc.RootElement)));
    }

    [Fact]
    public async Task A_host_kill_and_a_person_unkill_go_through_the_store()
    {
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        Assert.Null(Error(await Send("host", Claim(0))));
        Assert.Null(Error(await Send("host", Message("seat-kill", new { killEpoch = 3 }))));
        Assert.Equal("killed", Error(await Send("host", Claim(2))));
        Assert.Null(Error(await Send("phone", Message("seat-unkill"), device: "phone-1")));
        Assert.Null(Error(await Send("host", Claim(2))));
    }

    // Review P1 (#7015): admission and hosting are rechecked inside every fenced attempt. A revocation that commits between a
    // claim's read and its commit makes the claim lose its race; its retry sees the revocation and refuses, leaving no holder.
    [Theory]
    [InlineData("revoked-host")]
    [InlineData("removed-device")]
    public async Task A_revocation_racing_a_claim_refuses_its_retry(string revocation)
    {
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        table.BeforeSubmit = async () =>
        {
            if (revocation == "revoked-host") { published.Remove(("host-a", A)); } else { removed.Add("host-a"); }
            Assert.Null((await store.RevokeHostAsync(Account, "host-a")).Error);
        };
        Assert.Equal("not-allowed", Error(await Send("host", Claim(0))));
        var read = await Send("app", Message("seat-read", new { roleId = Seat }), device: "laptop");
        Assert.Equal("noHolder", read.GetProperty("seat").GetProperty("binding").GetProperty("state").GetString());
    }

    // Review P1 (#7015 at 5f58bca2): a removed device is refused before any store access, reads included.
    [Theory]
    [InlineData("seat-read-one")]
    [InlineData("seat-read-all")]
    [InlineData("seat-open")]
    public async Task A_removed_device_is_refused_before_reading_or_changing_seats(string op)
    {
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        removed.Add("phone-1");
        var reply = op switch
        {
            "seat-read-one" => await Send("pwa", Message("seat-read", new { roleId = Seat }), device: "phone-1"),
            "seat-read-all" => await Send("pwa", Message("seat-read", new { }), device: "phone-1"),
            _ => await Send("pwa", Message("seat-open", new { roleId = "22222222-2222-4222-8222-222222222222", roleClass = "builder" }), device: "phone-1"),
        };
        Assert.Equal("not-allowed", Error(reply));
        Assert.False(reply.TryGetProperty("seat", out var seat) && seat.ValueKind != JsonValueKind.Null);
        Assert.False(reply.TryGetProperty("seats", out var seats) && seats.ValueKind != JsonValueKind.Null);
    }

    // Self-review (gpt): a binding is reclaimed, renewed, released or ended only from the host it was claimed from, even when
    // another host publishes the same session ID.
    [Theory]
    [InlineData("seat-renew")]
    [InlineData("seat-release")]
    [InlineData("seat-end")]
    public async Task Only_the_claiming_host_renews_releases_or_ends_a_binding(string op)
    {
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        Assert.Null(Error(await Send("host", Claim(0))));
        published.Add(("host-b", A));
        Assert.Equal("held", Error(await Send("host", Claim(1), device: "host-b")));
        var binding = Message(op, new { roleId = Seat, epoch = 1, holderSessionId = A, activationId = ActA });
        Assert.Equal("stale", Error(await Send("host", binding, device: "host-b")));
        Assert.Null(Error(await Send("host", binding)));
    }

    // Self-review (gpt): a read that commits an expiry rechecks admission in each fenced attempt, so a removal that commits first
    // refuses its retry.
    [Fact]
    public async Task A_read_committing_an_expiry_rechecks_admission_on_its_retry()
    {
        Assert.Null(Error(await Send("pwa", Message("seat-open", new { roleId = Seat, roleClass = "builder" }), device: "phone-1")));
        Assert.Null(Error(await Send("host", Claim(0))));
        table.Now += TimeSpan.FromMinutes(2);
        table.BeforeSubmit = async () =>
        {
            removed.Add("phone-1");
            Assert.Null((await store.OpenAsync(Account, "22222222-2222-4222-8222-222222222222", "builder")).Error);
        };
        var reply = await Send("pwa", Message("seat-read", new { roleId = Seat }), device: "phone-1");
        Assert.Equal("not-allowed", Error(reply));
        Assert.False(reply.TryGetProperty("seat", out var seat) && seat.ValueKind != JsonValueKind.Null);
    }

    // Succession: a person quiesces a holder or vacates a pending one; a reader sees it quiescing, with no host.
    [Fact]
    public async Task Only_a_person_quiesces_or_vacates_and_readers_see_a_quiescing_binding()
    {
        Assert.Null(Error(await Send("host", Message("seat-open", new { roleId = Seat, roleClass = "builder" }))));
        Assert.Null(Error(await Send("host", Claim(0))));
        Assert.Equal("not-allowed", Error(await Send("host", Message("seat-quiesce", new { roleId = Seat }))));
        Assert.Equal("bad-request", Error(await Send("pwa", Message("seat-quiesce"), device: "phone-1")));
        Assert.Null(Error(await Send("pwa", Message("seat-quiesce", new { roleId = Seat }), device: "phone-1")));

        var binding = (await Send("app", Message("seat-read", new { roleId = Seat }), device: "laptop")).GetProperty("seat").GetProperty("binding");
        Assert.Equal(("quiescing", A, 1), (binding.GetProperty("state").GetString(), binding.GetProperty("holderSessionId").GetString(), binding.GetProperty("epoch").GetInt32()));
        Assert.DoesNotContain("host-a", binding.GetRawText());

        var vacate = Message("seat-vacate", new { roleId = Seat, epoch = 1, holderSessionId = A, activationId = ActA });
        Assert.Equal("not-allowed", Error(await Send("host", vacate)));
        Assert.Equal("bad-request", Error(await Send("app", Message("seat-vacate", new { roleId = Seat }), device: "laptop")));
        Assert.Null(Error(await Send("app", vacate, device: "laptop")));
        // Vacated: still shown quiescing until a successor claims it after the lease, never routed meanwhile.
        Assert.Equal("quiescing", (await Send("app", Message("seat-read", new { roleId = Seat }), device: "laptop")).GetProperty("seat").GetProperty("binding").GetProperty("state").GetString());
    }

    // Only the claiming host's seat-end proves a pending binding stopped, even once the session is unpublished; a release is stale.
    [Fact]
    public async Task Only_an_end_proves_a_pending_binding_stopped()
    {
        Assert.Null(Error(await Send("host", Message("seat-open", new { roleId = Seat, roleClass = "builder" }))));
        Assert.Null(Error(await Send("host", Claim(0))));
        Assert.Null(Error(await Send("pwa", Message("seat-quiesce", new { roleId = Seat }), device: "phone-1")));
        var binding = new { roleId = Seat, epoch = 1, holderSessionId = A, activationId = ActA };
        Assert.Equal("stale", Error(await Send("host", Message("seat-release", binding))));
        published.Clear();
        Assert.Null(Error(await Send("host", Message("seat-end", binding))));
    }

    // #6865 slice 3: the custody messages. Reads are any admitted device's; changes are the publishing host's, for the seat's
    // current binding, and every reply (refusals included) is a custody-result carrying custody state only.
    static readonly object Pr = new { kind = "pr", provider = "github", repository = "danswett/agent-bridge", number = 6865 };
    JsonElement Custody(string t, long revision = 0, object? subject = null, string session = A, int epoch = 1) =>
        Message(t, new { roleClass = "builder", subject = subject ?? Pr, roleId = Seat, epoch, holderSessionId = session, activationId = ActA, revision });

    [Fact]
    public async Task A_publishing_host_assigns_renews_and_releases_custody_and_readers_see_only_custody_state()
    {
        Assert.Null(Error(await Send("host", Message("seat-open", new { roleId = Seat, roleClass = "builder" }))));
        Assert.Null(Error(await Send("host", Claim(0))));
        var assigned = await Send("host", Custody("custody-assign"));
        Assert.Equal(("custody-result", (string?)null, 1L), (assigned.GetProperty("t").GetString(), Error(assigned), assigned.GetProperty("custody").GetProperty("revision").GetInt64()));
        Assert.Null(Error(await Send("host", Custody("custody-renew", revision: 1))));
        var read = await Send("pwa", Message("custody-read", new { roleClass = "builder", subject = Pr }), device: "phone-1");
        Assert.Equal(("assigned", Seat, "assigned"), (read.GetProperty("outcome").GetString(), read.GetProperty("custody").GetProperty("roleId").GetString(),
            read.GetProperty("custody").GetProperty("state").GetString()));
        Assert.Equal(6865, read.GetProperty("custody").GetProperty("subject").GetProperty("number").GetInt32());
        Assert.DoesNotContain("host-a", read.GetRawText());
        Assert.DoesNotContain(A, read.GetRawText());
        Assert.Null(Error(await Send("host", Custody("custody-release", revision: 1))));
        Assert.Equal("noMatch", (await Send("app", Message("custody-read", new { roleClass = "builder", subject = Pr }), device: "laptop")).GetProperty("outcome").GetString());
    }

    // #6865 slice 4: the roster projection. Any admitted device lists this account's custody, or one class's, custody fields only.
    [Fact]
    public async Task Any_admitted_device_lists_the_accounts_custody_by_class_with_custody_fields_only()
    {
        Assert.Null(Error(await Send("host", Message("seat-open", new { roleId = Seat, roleClass = "builder" }))));
        Assert.Null(Error(await Send("host", Claim(0))));
        var lane = new { kind = "lane", @namespace = "roster", key = "seats" };
        Assert.Null(Error(await Send("host", Custody("custody-assign"))));
        Assert.Null(Error(await Send("host", Custody("custody-assign", subject: lane))));
        Assert.Null(Error(await Send("host", Custody("custody-release", revision: 1, subject: lane))));

        // The seat read carries S.load: the seat's one assigned subject (the lane one was released); queued messages are not counted.
        var load = (await Send("pwa", Message("seat-read", new { roleId = Seat }), device: "phone-1")).GetProperty("seat").GetProperty("load");
        Assert.Equal(1, load.GetProperty("assignedSubjects").GetInt32());
        Assert.False(load.TryGetProperty("queuedMessages", out _));

        var all = await Send("pwa", Message("custody-list"), device: "phone-1");
        var records = all.GetProperty("records").EnumerateArray().ToList();
        Assert.Equal(("custody-result", (string?)null), (all.GetProperty("t").GetString(), Error(all)));
        Assert.Equal([("lane", "released", 2L), ("pr", "assigned", 1L)],
            records.Select(r => (r.GetProperty("subject").GetProperty("kind").GetString()!, r.GetProperty("state").GetString()!, r.GetProperty("revision").GetInt64())));
        Assert.All(records, r => Assert.Equal(Seat, r.GetProperty("roleId").GetString()));
        Assert.DoesNotContain("host-a", all.GetRawText());
        Assert.DoesNotContain(A, all.GetRawText());
        Assert.DoesNotContain(ActA, all.GetRawText());

        Assert.Equal(2, (await Send("app", Message("custody-list", new { roleClass = "builder" }), device: "laptop")).GetProperty("records").GetArrayLength());
        Assert.Equal(0, (await Send("app", Message("custody-list", new { roleClass = "reviewer" }), device: "laptop")).GetProperty("records").GetArrayLength());
        Assert.Equal("bad-request", Error(await Send("app", Message("custody-list", new { roleClass = "Not a class" }), device: "laptop")));
        Assert.Equal("bad-request", Error(await Send("app", Message("custody-list", new { roleClass = (string?)null }), device: "laptop")));
        Assert.Equal("bad-request", Error(await Send("app", Message("custody-list", new { subject = Pr }), device: "laptop")));
        // Too big for one frame: refused whole, never cut short (a missing key would read as no custody).
        var small = new RoleSeatIngress(store, (_, _, _) => true, (_, _, _) => Task.FromResult(true), listBudget: all.GetRawText().Length - 1);
        var refused = await small.HandleAsync(Account, "laptop", "app", false, Message("custody-list"));
        Assert.Equal("too-many", Error(refused));
        Assert.True(refused.GetProperty("records").ValueKind == JsonValueKind.Null);
        removed.Add("laptop");
        Assert.Equal(("custody-result", "not-allowed"), ((await Send("app", Message("custody-list"), device: "laptop")).GetProperty("t").GetString(),
            Error(await Send("app", Message("custody-list"), device: "laptop"))));
    }

    [Fact]
    public async Task Custody_changes_are_refused_for_people_other_hosts_bad_subjects_and_pending_devices()
    {
        Assert.Null(Error(await Send("host", Message("seat-open", new { roleId = Seat, roleClass = "builder" }))));
        Assert.Null(Error(await Send("host", Claim(0))));
        Assert.Equal("not-allowed", Error(await Send("pwa", Custody("custody-assign"), device: "phone-1")));
        published.Add(("host-b", A)); // another host publishing the same session id did not claim the seat
        Assert.Equal("stale", Error(await Send("host", Custody("custody-assign"), device: "host-b")));
        Assert.Equal("not-allowed", Error(await Send("host", Custody("custody-assign"), device: "host-c")));
        foreach (var subject in new object[] { new { kind = "pr", provider = "github", repository = "danswett/agent-bridge", number = 0 },
            new { kind = "lane", @namespace = "roster", key = "seats", number = 1 }, new { kind = "title", text = "Fix it" }, "pr" })
        { Assert.Equal("bad-request", Error(await Send("host", Custody("custody-assign", subject: subject)))); }
        var pending = await Send("host", Custody("custody-assign"), pending: true);
        Assert.Equal(("custody-result", "needs-device-approval"), (pending.GetProperty("t").GetString(), Error(pending)));
        removed.Add("host-a");
        Assert.Equal(("custody-result", "not-allowed"), ((await Send("host", Custody("custody-assign"))).GetProperty("t").GetString(), Error(await Send("host", Custody("custody-assign")))));
    }
}