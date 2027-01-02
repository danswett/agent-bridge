using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6866 step 4b: the host's seat client, against a relay serving roleSeatsV1 and against a scripted fake with fake time.
public sealed class RoleSeatClientTests
{
    const string Session = "aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa", Activation = "cccccccc-cccc-4ccc-8ccc-cccccccccccc", Role = "SG Quality Lead";

    static async Task Publish(Device host)
    {
        var now = DateTimeOffset.UtcNow;
        await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(new
        {
            v = 1, machine = host.Id, epoch = "0123456789abcdef", seq = 1, at = now, truncated = false,
            sessions = new[] { new { id = "aaaaaaaaaaaaaaaa", node = "agent_bridge_aaaaaaaaaaaaaaaa", sessionId = Session, name = "quality", state = "idle", since = now } },
        }));
    }

    [Fact]
    public async Task Without_a_relay_offering_seats_every_call_is_unavailable()
    {
        using var client = new RoleSeatClient();
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal("unavailable", (await client.ReadAsync(Role)).Error);
    }

    // The host opens the seat (it did not exist) and claims it; claiming again is the same binding; a session the host does not
    // publish cannot take it; an end that arrives during a claim waits for it and ends what it bound; and another host publishing
    // the same session cannot adopt the binding.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_launched_session_claims_renews_and_ends_its_catalog_seat()
    {
        await using var relay = await TestRelay.StartWithSeatsAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "desk", "host");
        await using var other = await relay.ConnectAsync(token, "laptop", "host");
        await Publish(host);
        await Publish(other);
        using var client = new RoleSeatClient();
        client.Attach(host.Relay);

        var claim = await client.ClaimAsync(Role, "builder", Session, Activation);
        Assert.Equal((null, RoleSeatId.For(Role), 1), (claim.Error, claim.RoleId, claim.Epoch));
        Assert.Equal(1, (await client.ClaimAsync(Role, "builder", Session, Activation)).Epoch);
        await client.RenewAllAsync();
        var holder = await client.ReadAsync(Role);
        Assert.Equal((null, Session, 1), (holder.Error, holder.HolderSessionId, holder.Epoch));
        Assert.Equal("not-allowed", (await client.ClaimAsync(Role, "builder", "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb", Activation)).Error);
        Assert.Null(await client.EndAsync(Role, Session));
        var ended = await client.ReadAsync(Role);
        Assert.Equal((null, (string?)null, 2), (ended.Error, ended.HolderSessionId, ended.Epoch));

        var racing = client.ClaimAsync(Role, "builder", Session, Activation);
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Null((await racing).Error);
        Assert.Null((await client.ReadAsync(Role)).HolderSessionId);

        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        using var foreign = new RoleSeatClient();
        foreign.Attach(other.Relay);
        Assert.Equal("stale", (await foreign.ClaimAsync(Role, "builder", Session, Activation)).Error);
    }

    // #8628 D9/D14: a restarted host recovers only its own binding. Held: renewed at its epoch. Cleared by a kill (lifted since):
    // gone, never claimed afresh. Quiesced for a handoff: reported so its exit stays watched, and its end is still the stop proof.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_recovery_renews_only_its_own_binding_and_never_reclaims_a_seat_a_kill_cleared()
    {
        await using var relay = await TestRelay.StartWithSeatsAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "desk", "host");
        await using var phone = await relay.ConnectAsync(token, "phone-1", "phone");
        await Publish(host);
        using (var before = new RoleSeatClient()) { before.Attach(host.Relay); Assert.Null((await before.ClaimAsync(Role, "builder", Session, Activation)).Error); }
        using var client = new RoleSeatClient();
        client.Attach(host.Relay);
        var renewed = await client.RecoverAsync(Role, "builder", Session, Activation);
        Assert.Equal(((string?)null, 1), (renewed.Error, renewed.Epoch));

        static JsonValueKind Ok(JsonElement reply) => reply.GetProperty("error").ValueKind;
        Assert.Equal(JsonValueKind.Null, Ok(await host.Relay.SeatRequestAsync(id => new { t = "seat-kill", id, killEpoch = 1L })));
        Assert.Equal(JsonValueKind.Null, Ok(await phone.Relay.SeatRequestAsync(id => new { t = "seat-unkill", id })));
        Assert.Equal("gone", (await client.RecoverAsync(Role, "builder", Session, Activation)).Error);
        Assert.Null((await client.ReadAsync(Role)).HolderSessionId);

        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal(JsonValueKind.Null, Ok(await phone.Relay.SeatRequestAsync(id => new { t = "seat-quiesce", id, roleId = RoleSeatId.For(Role) })));
        Assert.Equal("quiesced", (await client.RecoverAsync(Role, "builder", Session, Activation)).Error);
        Assert.Null(await client.EndAsync(Role, Session, Activation));
    }

    // #6865 slice 4b: custody first. An assigned subject resolves to its seat's holder now, a released one is a proven no-match,
    // and a relay without seats (or custody) answers unavailable, through custody-result replies matched like seat-result.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_subject_in_custody_resolves_to_its_seat_holder_through_the_relay()
    {
        var pr = new { kind = "pr", provider = "github", repository = "danswett/agent-bridge", number = 6865 };
        using (var offline = new RoleSeatClient())
        { Assert.Equal(("unavailable", "unknown"), ((await offline.ResolveCustodyAsync("builder", JsonSerializer.SerializeToElement(pr))).Error, "unknown")); }
        await using var relay = await TestRelay.StartWithSeatsAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "desk", "host");
        await Publish(host);
        using var client = new RoleSeatClient();
        client.Attach(host.Relay);
        var claim = await client.ClaimAsync(Role, "builder", Session, Activation);

        var assigned = await host.Relay.SeatRequestAsync(id => new { t = "custody-assign", id, roleClass = "builder", subject = pr, roleId = claim.RoleId, epoch = claim.Epoch, holderSessionId = Session, activationId = Activation, revision = 0L });
        Assert.Equal(("custody-result", JsonValueKind.Null), (assigned.GetProperty("t").GetString(), assigned.GetProperty("error").ValueKind));
        var held = await client.ResolveCustodyAsync("builder", JsonSerializer.SerializeToElement(pr));
        Assert.Equal(((string?)null, "assigned", claim.RoleId, (string?)Session, 1, 1L), (held.Error, held.Outcome, held.RoleId, held.HolderSessionId, held.Epoch, held.Revision));
        // #6866: the class's seats with their load, as the least-loaded fallback reads them; queuedMessages is not counted yet.
        var inClass = await client.ReadClassAsync("builder");
        Assert.Null(inClass.Error);
        Assert.Equal(new ClassSeat(claim.RoleId!, true, Session, 1, 1, null), Assert.Single(inClass.Seats));
        using (var detached = new RoleSeatClient()) { Assert.Equal("unavailable", (await detached.ReadClassAsync("builder")).Error); }

        Assert.Equal(JsonValueKind.Null, (await host.Relay.SeatRequestAsync(id => new { t = "custody-release", id, roleClass = "builder", subject = pr, roleId = claim.RoleId, epoch = claim.Epoch, holderSessionId = Session, activationId = Activation, revision = 1L })).GetProperty("error").ValueKind);
        var released = await client.ResolveCustodyAsync("builder", JsonSerializer.SerializeToElement(pr));
        Assert.Equal(((string?)null, "noMatch", (string?)null), (released.Error, released.Outcome, released.HolderSessionId));
        var other = await client.ResolveCustodyAsync("builder", JsonSerializer.SerializeToElement(new { kind = "lane", @namespace = "roster", key = "seats" }));
        Assert.Equal(((string?)null, "noMatch"), (other.Error, other.Outcome));
    }

    // gpt #7216 P1: both custody reads are for one connection and one account. A relay replaced (another account, or a reconnect)
    // during either read makes custody unknown, never account A's custody joined to account B's seat; an unchanged one says its account.
    [Theory]
    [InlineData(null, "assigned", "account-a")]
    [InlineData("custody-read", "assigned", null)]
    [InlineData("seat-read", "assigned", null)]
    [InlineData(null, "noMatch", "account-a")]
    [InlineData("custody-read", "noMatch", null)]
    public async Task Custody_and_its_seat_are_read_for_one_connection_or_are_unknown(string? replacedDuring, string outcome, string? account)
    {
        object a = new(), b = new();
        var current = (Connection: a, Account: "account-a");
        var roleId = RoleSeatId.For("builder-1");
        using var client = new RoleSeatClient(new FakeTimeProvider(), null, (message, _) =>
        {
            var t = JsonSerializer.SerializeToElement(message(1)).GetProperty("t").GetString();
            if (t == replacedDuring) { current = (b, "account-b"); }
            object reply = t == "custody-read"
                ? new { t = "custody-result", id = 1, error = (string?)null, outcome, custody = new { roleId, revision = 4L } }
                : new { t = "seat-result", id = 1, error = (string?)null, seat = new { holderEpoch = 2, binding = new { state = "active", holderSessionId = Session } } };
            return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(reply));
        }) { Connection = () => current };

        var held = await client.ResolveCustodyAsync("builder", JsonSerializer.SerializeToElement(new { kind = "lane", @namespace = "roster", key = "seats" }));

        Assert.Equal(account is null ? ("unavailable", "unknown", (string?)null, (string?)null) : (null, outcome, outcome == "assigned" ? Session : null, account),
            (held.Error, held.Outcome, held.HolderSessionId, held.Account));
        if (account is not null)
        {
            // Still the connection it was read on, until another (even for the same account) is attached.
            Assert.True(held.Current!());
            current = (new object(), "account-a");
            Assert.False(held.Current!());
        }
    }

    // Scripted relay replies; a renewal can be held, left unanswered, or answered from a queue or a default.
    sealed class FakeRelay
    {
        public readonly Queue<string?> Renewals = new(), Ends = new();
        public readonly List<string> Sent = [];
        public string? RenewDefault, FirstUnheld, EndReply, ClaimError;
        public readonly List<int> EndEpochs = [];
        // The relay's own record of the binding, as seat-read shows it (succession: EndAsync ends what the relay holds).
        public readonly Dictionary<string, int> Epochs = [];
        public readonly Dictionary<string, (string Session, string Activation)> Holders = [];
        public Task? HoldRenew;
        // Held once: the next seat-read waits for it (keeping its caller's role gate taken).
        public Task? HoldRead;
        public bool RenewUnanswered, ClaimUnanswered;
        // seat-read shows the holder's binding pending (quiescing), as after a lapse.
        public bool Pending;
        public int RenewsDone;
        // A seat the relay has no row for: its own read is bad-request; the whole list (null: unreadable) leaves it out.
        public string[]? Listed = ["other-role"];
        public bool Absent;
        // Awaited before answering each request, by type.
        public Func<string, Task>? Before;

        public async Task<JsonElement?> Send(Func<long, object> message, CancellationToken ct)
        {
            var m = JsonSerializer.SerializeToElement(message(1));
            var t = m.GetProperty("t").GetString()!;
            Sent.Add(t);
            if (Before is { } before) { await before(t); }
            if (t == "seat-renew")
            {
                if (HoldRenew is { } hold) { await hold; }
                else { FirstUnheld ??= m.GetProperty("roleId").GetString(); }
                Interlocked.Increment(ref RenewsDone);
                if (RenewUnanswered) { return null; }
            }
            if (t == "seat-end") { EndEpochs.Add(m.GetProperty("epoch").GetInt32()); }
            if (t == "seat-read" && HoldRead is { } readHold) { HoldRead = null; await readHold; }
            if (t == "seat-end" && EndReply is { } raw) { return JsonDocument.Parse(raw).RootElement; }
            if (t == "seat-claim" && ClaimError is { } refused) { return JsonSerializer.SerializeToElement(new { error = refused }); }
            var role = m.TryGetProperty("roleId", out var r) ? r.GetString()! : "";
            if (t == "seat-read" && Absent && role.Length > 0) { return JsonSerializer.SerializeToElement(new { error = "bad-request" }); }
            if (t == "seat-read" && Absent)
            {
                return Listed is { } listed ? JsonSerializer.SerializeToElement(new { error = (string?)null, seats = listed.Select(id => new { roleId = id }) })
                    : JsonSerializer.SerializeToElement(new { error = "unavailable" });
            }
            var epoch = Epochs.GetValueOrDefault(role);
            if (t == "seat-claim") { Pending = false; Epochs[role] = ++epoch; Holders[role] = (m.GetProperty("holderSessionId").GetString()!, m.GetProperty("activationId").GetString()!); }
            if (t == "seat-claim" && ClaimUnanswered) { ClaimUnanswered = false; return null; }
            if (t == "seat-read" && Holders.TryGetValue(role, out var h))
            { return JsonSerializer.SerializeToElement(new { error = (string?)null, seat = new { holderEpoch = epoch, binding = new { state = Pending ? "quiescing" : "active", holderSessionId = h.Session, activationId = h.Activation } } }); }
            if (t == "seat-end")
            {
                var ended = Ends.Count > 0 ? Ends.Dequeue() : null;
                if (ended is null) { Holders.Remove(role); }
                return JsonSerializer.SerializeToElement(new { error = ended });
            }
            return JsonSerializer.SerializeToElement<object>(t switch
            {
                "seat-read" => new { error = (string?)null, seat = new { holderEpoch = epoch, binding = new { state = "noHolder" } } },
                "seat-claim" => new { error = (string?)null, seat = new { holderEpoch = epoch } },
                "seat-renew" => new { error = Renewals.Count > 0 ? Renewals.Dequeue() : RenewDefault },
                "seat-end" => new { error = Ends.Count > 0 ? Ends.Dequeue() : null },
                _ => new { error = (string?)null },
            });
        }

        public async Task Settle(int renewals)
        {
            for (var i = 0; i < 500 && Volatile.Read(ref RenewsDone) < renewals; i++) { await Task.Delay(10); }
            Assert.True(Volatile.Read(ref RenewsDone) >= renewals);
        }
    }

    // The role roster's one read of every seat: an active holder's ID only, never a pending (quiescing) holder's; a reply that
    // cannot be read is unavailable, never an empty list.
    [Fact]
    public async Task Reading_every_seat_keeps_only_an_active_holders_id()
    {
        object reply = new { };
        object? sent = null;
        using var client = new RoleSeatClient(new FakeTimeProvider(), null, (message, _) =>
        { sent = message(1); return Task.FromResult<JsonElement?>(JsonSerializer.SerializeToElement(reply)); });
        object Seat(string id, string binding, string holder) => new { roleId = id, roleClass = "lead", state = "open", holderEpoch = 2, binding = new { state = binding, holderSessionId = holder } };
        reply = new { error = (string?)null, seats = new[] { Seat("r1", "active", "s1"), Seat("r2", "quiescing", "s2") } };

        var all = await client.ReadAllAsync();

        Assert.Equal("""{"t":"seat-read","id":1}""", JsonSerializer.Serialize(sent));
        Assert.Equal([new SeatView("r1", "lead", "open", "active", "s1"), new SeatView("r2", "lead", "open", "quiescing", null)], all.Seats);
        reply = new { error = (string?)null, seats = new[] { new { roleId = "r1" } } };
        var unreadable = await client.ReadAllAsync();
        Assert.Equal(("unavailable", 0), (unreadable.Error, unreadable.Seats.Count));
    }

    // r5092206176 (#9246): a claim whose reply was lost may have committed. The launch hook's retry adopts it, or claims at the
    // epoch the lost claim named, but never retakes a seat a kill vacated (and an unkill reopened) meanwhile; a deliberate claim may.
    [Theory]
    [InlineData("committed", null)]
    [InlineData("committed-then-killed", "stale")]
    [InlineData("not-committed", null)]
    public async Task A_retry_after_a_lost_claim_reply_never_retakes_a_seat_a_kill_cleared(string mode, string? retried)
    {
        var (_, relay, client) = Fake();
        using var _c = client;
        var roleId = RoleSeatId.For(Role);
        if (mode == "not-committed") { relay.ClaimError = "unavailable"; } else { relay.ClaimUnanswered = true; }
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.ClaimError = null;
        if (mode == "committed-then-killed") { relay.Holders.Remove(roleId); relay.Epochs[roleId]++; }

        var retry = await client.ClaimAsync(Role, "builder", Session, Activation, retry: true);

        Assert.Equal(retried, retry.Error);
        Assert.Equal(mode != "committed-then-killed", relay.Holders.ContainsKey(roleId));
        if (mode == "committed-then-killed") { Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error); }
    }

    [Fact] // #10630 (#9246): a refused automatic retry keeps the fence, so a late commit that a kill then cleared is never retaken.
    public async Task A_refused_retry_keeps_the_fence_of_a_claim_that_may_still_commit()
    {
        var (_, relay, client) = Fake(); using var _c = client;
        var roleId = RoleSeatId.For(Role);
        relay.ClaimError = "unavailable";
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.ClaimError = "not-allowed";
        Assert.Equal("not-allowed", (await client.ClaimAsync(Role, "builder", Session, Activation, retry: true)).Error);
        relay.ClaimError = null;
        relay.Epochs[roleId] = 2; // the first claim committed late (epoch 1); a kill and an unkill then cleared the seat
        Assert.Equal("stale", (await client.ClaimAsync(Role, "builder", Session, Activation, retry: true)).Error);
        Assert.False(relay.Holders.ContainsKey(roleId));
    }

    [Fact] // r5092387865: the relay's binding decides the end, so its stop proof goes though an older activation is held.
    public async Task An_end_after_a_lost_claim_reply_ends_the_relays_binding_though_an_older_activation_is_held()
    {
        var (_, relay, client) = Fake(); using var _c = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.ClaimUnanswered = true;
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb")).Error);
        Assert.Equal((null, true), (await client.EndAsync(Role, Session, "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"), relay.Sent.Contains("seat-end")));
    }

    static (FakeTimeProvider Time, FakeRelay Relay, RoleSeatClient Client) Fake()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var relay = new FakeRelay();
        return (time, relay, new RoleSeatClient(time, null, relay.Send));
    }

    // Readers (#7046 at 174cca7e): a renewal refused not-allowed (the registry not yet republished after a reconnect) keeps the
    // binding and retries; only a whole lease without a renewal, or a final refusal, gives it up. The client's own 20 s timer
    // also renews as fake time advances.
    [Fact]
    public async Task A_not_allowed_renewal_is_retried_until_a_whole_lease_passes_and_a_final_refusal_drops_at_once()
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        int Renews() => relay.Sent.Count(t => t == "seat-renew");
        relay.RenewDefault = "not-allowed";
        await client.RenewAllAsync();
        time.Advance(TimeSpan.FromSeconds(40));
        await client.RenewAllAsync();
        var kept = Renews();
        await client.RenewAllAsync();
        Assert.Equal(kept + 1, Renews());
        // Every take-back starts by opening the seat (seat-open), whichever way it then binds.
        int Claims() => relay.Sent.Count(t => t == "seat-open");
        var claims = Claims();
        time.Advance(TimeSpan.FromSeconds(21));
        await client.RenewAllAsync();
        // Succession: a lapsed binding is pending at the relay, not gone, so the client takes it back once for the same session.
        Assert.Equal(claims + 1, Claims());

        relay.RenewDefault = null;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Renewals.Enqueue("stale");
        claims = Claims();
        await client.RenewAllAsync();
        Assert.Equal(claims + 1, Claims());
    }

    // Succession: a binding the client cannot take back (a person quiesced it, so the relay answers held) is kept only for its end,
    // whose seat-end with that binding's epoch is the stop proof a successor waits for.
    [Fact]
    public async Task A_binding_it_cannot_take_back_is_ended_with_its_own_epoch_as_the_stop_proof()
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Renewals.Enqueue("stale");
        relay.ClaimError = "held";
        await client.RenewAllAsync();

        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal(1, relay.EndEpochs.Single());
        Assert.Equal("stale", await client.EndAsync(Role, Session));
    }

    // #8224 read: an end for a seat the relay has no row for (never opened, or deleted) settles as stale once the whole list,
    // read cleanly, confirms it absent; an unreadable list, or a list that still names it, keeps the refusal so the end is resent.
    [Theory]
    [InlineData("absent", "stale")]
    [InlineData("unreadable", "bad-request")]
    [InlineData("listed", "bad-request")]
    public async Task An_end_for_a_seat_the_relay_has_no_row_for_settles_only_once_confirmed_absent(string list, string expected)
    {
        var (_, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Absent = true;
        relay.Listed = list switch { "absent" => ["other-role"], "listed" => [RoleSeatId.For(Role)], _ => null };
        Assert.Equal(expected, await client.EndAsync(Role, Session, Activation));
        Assert.Empty(relay.EndEpochs);
    }

    // #8651: an end's reads and its seat-end are for one connection and account. A switch while reading (the seat, or the whole
    // list that would confirm it absent) or while seat-end's reply comes back leaves the end unconfirmed: nothing is settled or
    // forgotten, and it is resent.
    [Theory]
    [InlineData("read", false, null)]
    [InlineData("list", true, "stale")]
    [InlineData("end", false, "stale")]
    public async Task An_end_whose_account_switches_mid_end_is_unavailable_and_resent(string switchDuring, bool absent, string? retried)
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var relay = new FakeRelay();
        object a = new(), b = new();
        var current = (Connection: a, Account: "account-a");
        using var client = new RoleSeatClient(time, null, relay.Send) { Connection = () => current };
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Absent = absent;
        var reads = 0;
        relay.Before = t =>
        {
            if (switchDuring == "end" ? t == "seat-end" : t == "seat-read" && ++reads == (switchDuring == "read" ? 1 : 2)) { current = (b, "account-b"); }
            return Task.CompletedTask;
        };

        Assert.Equal("unavailable", await client.EndAsync(Role, Session, Activation));
        Assert.Equal(switchDuring == "end" ? 1 : 0, relay.Sent.Count(t => t == "seat-end"));

        relay.Before = null;
        current = (a, "account-a");
        Assert.Equal(retried, await client.EndAsync(Role, Session, Activation));
        Assert.Equal(absent ? 0 : 1, relay.EndEpochs.Count);
    }

    // #8224 read: an end bound to one activation leaves the same session's binding under another (a resume that claimed afresh)
    // alone, sending no seat-end and keeping its renewal; the matching activation ends it.
    [Fact]
    public async Task An_end_for_an_older_activation_leaves_the_resumed_binding_alone()
    {
        var (_, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal("stale", await client.EndAsync(Role, Session, "dddddddd-dddd-4ddd-8ddd-dddddddddddd"));
        Assert.Empty(relay.EndEpochs);
        var renewals = relay.Sent.Count(t => t == "seat-renew");
        await client.RenewAllAsync();
        Assert.Equal(renewals + 1, relay.Sent.Count(t => t == "seat-renew"));
        Assert.Null(await client.EndAsync(Role, Session, Activation));
        Assert.Single(relay.EndEpochs);
    }

    // Self-review: once a session's end was asked for, a late renewal refusal never takes its seat back.
    [Fact]
    public async Task An_ended_session_is_never_taken_back_by_a_late_renewal_refusal()
    {
        var (_, relay, client) = Fake();
        using var _client = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var release = new TaskCompletionSource();
        relay.HoldRenew = release.Task;
        relay.Renewals.Enqueue("stale");
        var renewing = client.RenewAllAsync();
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(Role, Session));
        int Claims() => relay.Sent.Count(t => t == "seat-claim");
        var claims = Claims();
        release.SetResult();
        await renewing;
        Assert.Equal(claims, Claims());
    }

    // Copilot review (#7238): an end already waiting for the role gate is seen by a take-back queued ahead of it.
    [Fact]
    public async Task An_end_waiting_for_the_gate_stops_a_take_back_queued_before_it()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UnixEpoch);
        var relay = new FakeRelay();
        var lost = new TaskCompletionSource();
        using var client = new RoleSeatClient(time, m => { if (m.Contains("binding lost", StringComparison.Ordinal)) { lost.TrySetResult(); } }, relay.Send);
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        int Claims() => relay.Sent.Count(t => t == "seat-open"); // every take-back opens the seat first
        var claims = Claims();
        var release = new TaskCompletionSource();
        relay.HoldRead = release.Task;
        var holding = client.EndAsync(Role, "bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb"); // takes the gate and waits in its read
        relay.Renewals.Enqueue("stale");
        var renewing = client.RenewAllAsync();
        await lost.Task; // the lost binding's take-back now waits for the gate
        var ending = client.EndAsync(Role, Session); // queues behind it
        release.SetResult();
        Assert.Equal("stale", await holding);
        await renewing;
        Assert.Null(await ending);
        Assert.Equal(claims, Claims());
    }

    // #9246: a stale renewal takes back only this session's own binding, held or pending after a lapse; a seat a person or a kill
    // vacated, or another session took, is never claimed afresh.
    [Theory]
    [InlineData("pending", 1)]
    [InlineData("vacated", 0)]
    [InlineData("taken", 0)]
    public async Task A_stale_renewal_takes_back_only_its_own_binding(string seat, int claims)
    {
        var (_, relay, client) = Fake();
        using var _client = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var role = RoleSeatId.For(Role);
        if (seat == "pending") { relay.Pending = true; }
        else if (seat == "vacated") { relay.Holders.Remove(role); relay.Epochs[role]++; }
        else { relay.Holders[role] = ("other-session", Activation); relay.Epochs[role]++; }
        relay.Renewals.Enqueue("stale");
        int Claims() => relay.Sent.Count(t => t == "seat-claim");
        var before = Claims();
        await client.RenewAllAsync();
        Assert.Equal(claims, Claims() - before);
        Assert.Equal(seat == "pending" ? null : "stale", await client.EndAsync(Role, Session));
    }

    // #8224 review: an older activation's exit retry that runs after a renewal dropped the newer activation's binding, but before
    // its take-back, is stale and must not stop that take-back.
    [Fact]
    public async Task An_older_activations_end_never_stops_the_take_back_of_a_newer_one()
    {
        var (_, relay, client) = Fake();
        using var _client = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var block = new TaskCompletionSource();
        var once = 0;
        relay.Before = t => t == "seat-read" && Interlocked.Exchange(ref once, 1) == 0 ? block.Task : Task.CompletedTask;
        var release = new TaskCompletionSource();
        relay.HoldRenew = release.Task;
        relay.Renewals.Enqueue("stale");
        var renewing = client.RenewAllAsync();
        // Holds the role gate on its read, so the older exit queues ahead of the take-back.
        var blocker = client.EndAsync(Role, "another-session");
        var oldExit = client.EndAsync(Role, Session, "activation-older");
        release.SetResult();
        await relay.Settle(1);
        await Task.Delay(50);
        int Opens() => relay.Sent.Count(t => t == "seat-open");
        var opens = Opens();
        block.SetResult();
        Assert.Equal("stale", await blocker);
        Assert.Equal("stale", await oldExit);
        await renewing;
        Assert.Equal(opens + 1, Opens());
        Assert.DoesNotContain("seat-end", relay.Sent);
    }

    // Re-review: an end ends the relay's own record of the session's binding, not this host's memory of it, which a take-back whose
    // reply was lost (or a kill, or a lapse) can leave behind; a binding the relay no longer holds for the session is stale.
    [Fact]
    public async Task An_end_ends_the_binding_the_relay_holds_for_the_session_at_the_relays_epoch()
    {
        var (_, relay, client) = Fake();
        using var _client = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Epochs[RoleSeatId.For(Role)] = 3;

        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal([3], relay.EndEpochs);
        Assert.Equal("stale", await client.EndAsync(Role, Session));
        Assert.Equal([3], relay.EndEpochs);
    }

    // Self-review: an end the relay could not confirm before the lease passed is kept, so the next EndAsync still sends it.
    [Fact]
    public async Task An_unconfirmed_end_is_kept_past_its_lease_and_sent_again()
    {
        var (time, relay, client) = Fake();
        using var _client = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(Role, Session));
        time.Advance(RoleSeatClient.Lease);
        await client.RenewAllAsync();
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal([1, 1], relay.EndEpochs);
    }

    // An end the relay did not confirm keeps the binding, unrenewed, so a retry re-sends seat-end.
    [Fact]
    public async Task An_end_the_relay_did_not_confirm_is_kept_unrenewed_and_retried()
    {
        var (_, relay, client) = Fake();
        using var __ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(Role, Session));
        await client.RenewAllAsync();
        Assert.DoesNotContain("seat-renew", relay.Sent);
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal(2, relay.Sent.Count(t => t == "seat-end"));
        Assert.Equal("stale", await client.EndAsync(Role, Session));
    }

    // A malformed reply confirms nothing: claims, reads and ends answer unavailable rather than throw or succeed.
    [Theory]
    [InlineData("""{"error":null}""")]
    [InlineData("{}")]
    [InlineData("""{"error":42}""")]
    [InlineData("[]")]
    public async Task A_malformed_reply_is_unavailable_rather_than_a_throw_or_a_success(string reply)
    {
        using var client = new RoleSeatClient(null, null, (_, _) => Task.FromResult<JsonElement?>(JsonDocument.Parse(reply).RootElement));
        Assert.Equal("unavailable", (await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        Assert.Equal("unavailable", (await client.ReadAsync(Role)).Error);
        var (_, relay, held) = Fake();
        using var __ = held;
        Assert.Null((await held.ClaimAsync(Role, "builder", Session, Activation)).Error);
        relay.EndReply = reply == """{"error":null}""" ? null : reply;
        if (relay.EndReply is not null) { Assert.Equal("unavailable", await held.EndAsync(Role, Session)); Assert.NotEqual("stale", await held.EndAsync(Role, Session)); }
    }

    // Self-review (gpt): an end refused after a whole lease from the claim keeps the binding for its retry when a renewal may have
    // reached the relay since: one in flight, one sent but unanswered (even if a later one was refused), or one whose unknown
    // outcome came back late.
    [Theory]
    [InlineData("in-flight")]
    [InlineData("unanswered")]
    [InlineData("unanswered-then-refused")]
    [InlineData("unknown-late")]
    public async Task A_possible_renewal_keeps_the_binding_for_the_end_retry(string renewal)
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        Assert.Null((await client.ClaimAsync(Role, "builder", Session, Activation)).Error);
        var release = new TaskCompletionSource();
        if (renewal is "in-flight" or "unknown-late") { relay.HoldRenew = release.Task; }
        relay.RenewUnanswered = renewal.StartsWith("unanswered", StringComparison.Ordinal);
        time.Advance(TimeSpan.FromSeconds(renewal == "unknown-late" ? 20 : 40));
        if (renewal == "unknown-late")
        {
            time.Advance(TimeSpan.FromSeconds(15));
            (relay.RenewDefault, relay.HoldRenew) = ("unknown", null);
            release.SetResult();
            await relay.Settle(1);
        }
        if (renewal == "unanswered-then-refused") { await client.RenewAllAsync(); relay.RenewUnanswered = false; }
        if (renewal is "unanswered-then-refused" or "unknown-late") { relay.RenewDefault = "not-allowed"; }
        time.Advance(TimeSpan.FromSeconds(renewal == "unknown-late" ? 45 : 21));
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(Role, Session));
        if (renewal == "in-flight") { relay.HoldRenew = null; release.SetResult(); await client.RenewAllAsync(); }
        Assert.Null(await client.EndAsync(Role, Session));
        Assert.Equal(2, relay.Sent.Count(t => t == "seat-end"));
    }

    // Self-review (gpt): a renewal queued behind the relay's in-flight limit counts from when it was sent, not when it was queued.
    [Fact]
    public async Task A_queued_renewal_counts_from_when_it_was_sent()
    {
        var (time, relay, client) = Fake();
        using var _ = client;
        relay.RenewUnanswered = true;
        string[] roles = ["Role A", "Role B", "Role C"];
        foreach (var role in roles) { Assert.Null((await client.ClaimAsync(role, "builder", Session, Activation)).Error); }
        var release = new TaskCompletionSource();
        relay.HoldRenew = release.Task;
        time.Advance(TimeSpan.FromSeconds(20));
        time.Advance(TimeSpan.FromSeconds(29));
        relay.HoldRenew = null;
        release.SetResult();
        await relay.Settle(3);
        (relay.RenewUnanswered, relay.RenewDefault) = (false, "not-allowed");
        time.Advance(TimeSpan.FromSeconds(31));
        var queued = roles.Single(r => RoleSeatId.For(r) == relay.FirstUnheld);
        relay.Ends.Enqueue("busy");
        Assert.Equal("busy", await client.EndAsync(queued, Session));
        Assert.Null(await client.EndAsync(queued, Session));
    }
}
