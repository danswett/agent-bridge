using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

// R2 (#6866): fleet.find { role } resolves a catalog role's seat holder through the relay's seat store, then finds it by its ID.
public sealed partial class FleetFindTests
{
    sealed class Seats(SeatHolder holder, SeatList? all = null, CustodyHolder? custody = null, ClassSeats? inClass = null) : IRoleSeatClient
    {
        public readonly List<string> Classes = [];
        public Task<ClassSeats> ReadClassAsync(string roleClass, CancellationToken ct = default)
        { Classes.Add(roleClass); return Task.FromResult(inClass ?? new ClassSeats(null, [])); }
        public readonly List<string> Read = [];
        public int ReadAll;
        public Action? OnReadAll;
        public Task<SeatList> ReadAllAsync(CancellationToken ct = default) { ReadAll++; OnReadAll?.Invoke(); return Task.FromResult(all ?? new("unavailable", [])); }
        public readonly List<(string RoleClass, string Subject)> Custody = [];
        public CustodyHolder? Later;
        public Task<CustodyHolder> ResolveCustodyAsync(string roleClass, JsonElement subject, CancellationToken ct = default)
        {
            Custody.Add((roleClass, subject.GetRawText()));
            return Task.FromResult(Custody.Count > 1 && Later is { } later ? later : custody ?? new CustodyHolder("unavailable", "unknown", null, null, 0, 0));
        }
        public Task<SeatClaim> ClaimAsync(string roleName, string roleClass, string sessionId, string activationId, CancellationToken ct = default) => throw new NotSupportedException();
        public Task<SeatHolder> ReadAsync(string roleName, CancellationToken ct = default) { Read.Add(roleName); return Task.FromResult(holder); }
        public Task<string?> EndAsync(string roleName, string sessionId, CancellationToken ct = default) => throw new NotSupportedException();
        public readonly List<string> ReadIds = [];
        public Task<SeatHolder> ReadIdAsync(string roleId, CancellationToken ct = default) { ReadIds.Add(roleId); return Task.FromResult(holder); }
    }

    FleetList WithSeats(IRoleSeatClient? seats, params FleetMachine[] machines) => new(store, new Roster(machines), audit: new AgentAuditLog(root))
    { AuditFleetList = audited.Add, LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { }, Seats = seats };

    [Fact]
    public async Task A_role_finds_its_seat_holder_as_by_its_session_id()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, RoleSeatId.For("chief"), Uuid, 3));
        var row = new FleetSession(Node, "Chief", "idle", Started, SessionId: Uuid);

        var result = await Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { role = "chief" });

        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.Equal(Node, result.GetProperty("session").GetProperty("node").GetString());
        Assert.Equal(["chief"], seats.Read);
        // R2b: the seat it was resolved through, for the send to carry.
        Assert.Equal((RoleSeatId.For("chief"), 3), (result.GetProperty("seat").GetProperty("roleId").GetString(), result.GetProperty("seat").GetProperty("epoch").GetInt32()));
    }

    // #10434: the host's own send to a role (the compaction-cap alert) routes as fleet.find { role } does: the seat's holder, its machine,
    // and the seat it went through, so the relay admits the put only for that seat.
    [Fact]
    public async Task The_host_routes_a_role_to_its_seat_holders_machine_and_names_the_seat()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, RoleSeatId.For("chief"), Uuid, 3));
        var row = new FleetSession(Node, "Chief", "idle", Started, SessionId: Uuid);

        var route = await WithSeats(seats, DiscoveryMachine("other", row) with { Verified = true }).RouteRoleAsync("chief", default);

        Assert.Equal(("other", Uuid, new AgentBridge.Host.Lite.RoleSeatPut(RoleSeatId.For("chief"), 3, Uuid)), route);
    }

    // Null only when the role provably has no holder: the cap's alert is then unrouted for good, so a seat or registry it cannot read
    // now is refused instead, and the alert is tried again.
    [Theory]
    [InlineData(Uuid, 3, "ended")]
    [InlineData(null, 0, "idle")]
    public async Task The_host_routes_nowhere_a_role_whose_holder_is_gone_or_missing(string? holder, int epoch, string state)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, RoleSeatId.For("chief"), holder, epoch));
        var row = new FleetSession(Node, "Chief", state, Started, SessionId: Uuid);

        Assert.Null(await WithSeats(seats, DiscoveryMachine("other", row) with { Verified = true }).RouteRoleAsync("chief", default));
    }

    [Theory]
    [InlineData("unavailable", true, "seat unavailable")]
    [InlineData(null, false, FleetLookupOutcome.TargetUnreachable)]
    public async Task A_role_the_host_cannot_route_now_is_refused_not_called_holderless(string? error, bool online, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(error, RoleSeatId.For("chief"), Uuid, 3));
        var row = new FleetSession(Node, "Chief", "idle", Started, SessionId: Uuid);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            WithSeats(seats, DiscoveryMachine("other", row) with { Verified = true, Online = online }).RouteRoleAsync("chief", default));

        Assert.Contains(says, refused.Message);
    }

    [Theory]
    [InlineData("unavailable", null, "seat unavailable")]
    [InlineData(null, null, "has no holder")]
    public async Task A_role_with_no_readable_holder_is_refused(string? error, string? holder, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var op = WithSeats(new Seats(new(error, RoleSeatId.For("chief"), holder, 0)), DiscoveryMachine("a") with { Verified = true });

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { role = "chief" }));

        Assert.StartsWith("refused: fleet.find role chief", refused.Message);
        Assert.Contains(says, refused.Message);
    }

    [Fact]
    public async Task A_role_mixed_with_another_selector_or_without_a_seat_client_never_reads_a_seat()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, RoleSeatId.For("chief"), Uuid, 1));
        var machine = DiscoveryMachine("a") with { Verified = true };
        foreach (var data in new object[] { new { role = "chief", sessionId = Uuid }, new { role = "not a role" }, new { role = 5 } })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), data));
            Assert.StartsWith("refused: fleet.find role needs one catalog role name", refused.Message);
        }
        Assert.Empty(seats.Read);
        var pin = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), new { role = "chief", machine = "not-a-device" }));
        Assert.EndsWith("machine must be an exact device ID", pin.Message);
        var wait = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), new { role = "chief", waitMs = -1 }));
        Assert.StartsWith("refused: fleet.find waitMs", wait.Message);
        Assert.Empty(seats.Read);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(null, machine), new { role = "chief" }));
        Assert.Equal("refused: fleet.find role: this host reads no role seats", none.Message);
    }

    // A seat named by its canonical ID finds its verified holder now, as a role does, and says the seat it went through.
    [Fact]
    public async Task A_role_id_finds_its_seat_holder_and_says_the_seat()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seatId = RoleSeatId.For("chief");
        var seats = new Seats(new(null, seatId, Uuid, 4));
        var row = new FleetSession(Node, "Chief", "idle", Started, SessionId: Uuid);

        var result = await Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { roleId = seatId });

        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.Equal(Node, result.GetProperty("session").GetProperty("node").GetString());
        Assert.Equal([seatId], seats.ReadIds);
        Assert.Empty(seats.Read);
        Assert.Equal((seatId, 4), (result.GetProperty("seat").GetProperty("roleId").GetString(), result.GetProperty("seat").GetProperty("epoch").GetInt32()));
        // A holder whose row has ended is never routed to.
        var ended = await Find(WithSeats(seats, DiscoveryMachine("a", row with { State = "ended" }) with { Verified = true }), new { roleId = seatId });
        Assert.NotEqual("found", ended.GetProperty("result").GetString());
    }

    [Theory]
    [InlineData("unavailable", null, 0, "seat unavailable")]
    [InlineData(null, null, 0, "has no holder")]
    [InlineData(null, Uuid, 0, "has no holder")]
    public async Task A_role_id_with_no_current_holder_is_refused(string? error, string? holder, int epoch, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seatId = RoleSeatId.For("chief");
        var op = WithSeats(new Seats(new(error, seatId, holder, epoch)), DiscoveryMachine("a") with { Verified = true });

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { roleId = seatId }));

        Assert.StartsWith($"refused: fleet.find roleId {seatId}", refused.Message);
        Assert.Contains(says, refused.Message);
    }

    [Fact]
    public async Task A_noncanonical_or_mixed_role_id_never_reads_a_seat()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seatId = RoleSeatId.For("chief");
        var seats = new Seats(new(null, seatId, Uuid, 1));
        var machine = DiscoveryMachine("a") with { Verified = true };
        foreach (var data in new object[] { new { roleId = seatId.ToUpperInvariant() }, new { roleId = "{" + seatId + "}" }, new { roleId = seatId.Replace("-", "") },
            new { roleId = "12345678-90ab-1def-8111-111111111111" }, new { roleId = "12345678-90ab-4def-c111-111111111111" }, new { roleId = (object)5 },
            new { roleId = seatId, sessionId = Uuid }, new { roleId = seatId, role = "chief" }, new { roleId = seatId, name = "Chief" } })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), data));
            Assert.StartsWith("refused: fleet.find roleId needs one canonical seat ID", refused.Message);
        }
        Assert.Empty(seats.ReadIds);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(null, machine), new { roleId = seatId }));
        Assert.Equal("refused: fleet.find roleId: this host reads no role seats", none.Message);
    }

    // #6865 slice 4b: a class and a typed subject resolve the subject's custody holder, custody first, then find it by its ID.
    static readonly object Pr = new { kind = "pr", provider = "github", repository = "danswett/agent-bridge", number = 6865 };

    [Fact]
    public async Task A_subject_in_custody_finds_its_seat_holder_and_says_the_seat_and_revision()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), custody: new(null, "assigned", RoleSeatId.For("builder-1"), Uuid, 2, 7, "account-a", () => true));
        var row = new FleetSession(Node, "Builder", "idle", Started, SessionId: Uuid);

        var result = await Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { roleClass = "builder", subject = Pr });

        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.Equal((RoleSeatId.For("builder-1"), 2), (result.GetProperty("seat").GetProperty("roleId").GetString(), result.GetProperty("seat").GetProperty("epoch").GetInt32()));
        Assert.Equal(7, result.GetProperty("custody").GetProperty("revision").GetInt64());
        var (roleClass, subject) = Assert.Single(seats.Custody);
        Assert.Equal(("builder", 6865), (roleClass, JsonDocument.Parse(subject).RootElement.GetProperty("number").GetInt32()));
        Assert.Empty(seats.Read);
    }

    // gpt #7216 P1: custody read for one account never finds a holder through another account's registry, nor without an account,
    // nor once the connection it was read on has been replaced (even for the same account).
    [Theory]
    [InlineData("account-b", true, "answered for another account")]
    [InlineData(null, true, "no account it was read for")]
    [InlineData("account-a", false, "was replaced; ask again")]
    public async Task A_subjects_holder_is_found_only_in_the_account_and_connection_its_custody_was_read_on(string? account, bool current, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), custody: new(null, "assigned", RoleSeatId.For("builder-1"), Uuid, 2, 7, account, () => current));
        var row = new FleetSession(Node, "Builder", "idle", Started, SessionId: Uuid);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { roleClass = "builder", subject = Pr }));

        Assert.StartsWith("refused: fleet.find roleClass", refused.Message);
        Assert.Contains(says, refused.Message);
    }

    // Custody first: an assigned seat with no holder, unknown custody or an unreadable store HOLDS (never another seat); a proven
    // no-match with no open seat of the class held now refuses too.
    [Theory]
    [InlineData("assigned", null, null, "the subject's seat has no holder now; held")]
    [InlineData("unknown", null, null, "custody unknown")]
    [InlineData("noMatch", null, null, "no open seat of that class has a holder now")]
    [InlineData("unknown", "unavailable", null, "custody unavailable")]
    [InlineData("assigned", null, "not-a-session-id", "has no holder now")]
    public async Task A_subject_whose_custody_names_no_holder_now_is_refused(string outcome, string? error, string? holder, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), custody: new(error, outcome, RoleSeatId.For("builder-1"), holder, holder is null ? 0 : 1, 3, "account-a", () => true));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, DiscoveryMachine("a") with { Verified = true }), new { roleClass = "builder", subject = Pr }));

        Assert.StartsWith("refused: fleet.find roleClass builder", refused.Message);
        Assert.Contains(says, refused.Message);
    }

    // #6866: a subject in no custody goes to the open, held seat of its class with the least (assignedSubjects, queuedMessages,
    // roleId); closed or unheld seats never count, and nothing is assigned by the find.
    [Fact]
    public async Task A_subject_in_no_custody_finds_the_least_loaded_held_seat_with_the_lower_seat_id_on_a_tie()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        const string other = "11111111-1111-4111-8111-111111111111";
        var ids = new[] { RoleSeatId.For("builder-1"), RoleSeatId.For("builder-2") }.Order(StringComparer.Ordinal).ToArray();
        var seats = new Seats(new(null, "", null, 0), custody: new(null, "noMatch", null, null, 0, 9, "account-a", () => true), inClass: new(null, [
            new(RoleSeatId.For("builder-3"), true, other, 1, 3, null), new(ids[1], true, other, 1, 1, null), new(ids[0], true, Uuid, 5, 1, null),
            new(RoleSeatId.For("builder-4"), false, other, 1, 0, null), new(RoleSeatId.For("builder-5"), true, null, 0, 0, null)]));
        var row = new FleetSession(Node, "Builder", "idle", Started, SessionId: Uuid);

        var result = await Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { roleClass = "builder", subject = Pr });

        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.Equal((ids[0], 5), (result.GetProperty("seat").GetProperty("roleId").GetString(), result.GetProperty("seat").GetProperty("epoch").GetInt32()));
        Assert.Equal(["builder"], seats.Classes);
        Assert.Equal(2, seats.Custody.Count);
    }

    // Custody and the class's loads are two reads: a subject assigned (or a custody that changed or went unreadable) between
    // them is never routed to the least-loaded seat.
    [Theory]
    [InlineData("assigned", 10, null)]
    [InlineData("noMatch", 10, null)]
    [InlineData("unknown", 9, "unavailable")]
    public async Task A_subject_whose_custody_changes_while_the_class_is_read_is_never_routed_elsewhere(string outcome, long revision, string? error)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), custody: new(null, "noMatch", null, null, 0, 9, "account-a", () => true), inClass: new(null, [
            new(RoleSeatId.For("builder-1"), true, Uuid, 1, 0, null)]))
        { Later = new(error, outcome, RoleSeatId.For("builder-2"), "11111111-1111-4111-8111-111111111111", 1, revision, "account-a", () => true) };
        var row = new FleetSession(Node, "Builder", "idle", Started, SessionId: Uuid);

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, DiscoveryMachine("a", row) with { Verified = true }), new { roleClass = "builder", subject = Pr }));

        Assert.Equal("refused: fleet.find roleClass builder: custody changed while the class's seats were read; held, never routed elsewhere", refused.Message);
    }

    // The choice is never guessed: an unreadable class, or a held seat whose load is unknown, refuses rather than picking another.
    [Theory]
    [InlineData("unavailable", null, "seats unavailable")]
    [InlineData(null, null, "seats load unknown")]
    [InlineData(null, 2, "seats load unknown")]
    public async Task A_subject_in_no_custody_whose_seats_or_load_cannot_be_read_is_refused(string? error, int? queued, string says)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), custody: new(null, "noMatch", null, null, 0, 1, "account-a", () => true), inClass: new(error, error is not null ? [] : [
            new(RoleSeatId.For("builder-1"), true, Uuid, 1, queued is null ? null : 0, queued), new(RoleSeatId.For("builder-2"), true, Uuid, 1, 4, null)]));

        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, DiscoveryMachine("a") with { Verified = true }), new { roleClass = "builder", subject = Pr }));

        Assert.StartsWith("refused: fleet.find roleClass builder", refused.Message);
        Assert.Contains(says, refused.Message);
    }

    [Fact]
    public async Task A_role_class_without_one_subject_object_or_mixed_with_another_selector_never_reads_custody()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var seats = new Seats(new(null, "", null, 0), custody: new(null, "assigned", RoleSeatId.For("builder-1"), Uuid, 1, 1));
        var machine = DiscoveryMachine("a") with { Verified = true };
        foreach (var data in new object[] { new { roleClass = "builder" }, new { roleClass = "builder", subject = "pr:github:x:1" }, new { roleClass = "Not a class", subject = Pr },
            new { roleClass = "builder", subject = Pr, role = "chief" }, new { roleClass = "builder", subject = Pr, sessionId = Uuid },
            // Rebuilt under the relay's rules before anything is forwarded: never a member it would refuse, nor one that grows when escaped.
            new { roleClass = "builder", subject = new { kind = "pr", provider = "github", repository = new string('a', 129), number = 1 } },
            new { roleClass = "builder", subject = new { kind = "pr", provider = "github", repository = new string('<', 12000), number = 1 } },
            new { roleClass = "builder", subject = new { kind = "pr", provider = "gitlab", repository = "x/y", number = 1 } },
            new { roleClass = "builder", subject = new { kind = "pr", provider = "github", repository = "x/y", number = 0 } },
            new { roleClass = "builder", subject = new { kind = "lane", @namespace = "roster", key = "seats", extra = 1 } } })
        {
            var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(seats, machine), data));
            Assert.True(refused.Message.StartsWith("refused: fleet.find roleClass needs", StringComparison.Ordinal) || refused.Message.StartsWith("refused: fleet.find role needs", StringComparison.Ordinal), refused.Message);
        }
        Assert.Empty(seats.Custody);
        var none = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(WithSeats(null, machine), new { roleClass = "builder", subject = Pr }));
        Assert.Equal("refused: fleet.find roleClass: this host reads no role seats", none.Message);
    }

    [Theory]
    [InlineData("pr:github:danswett/agent-bridge:6865", "pr")]
    [InlineData("issue:ado:org/project:12", "issue")]
    [InlineData("lane:roster:seats", "lane")]
    [InlineData("pr:github:danswett/agent-bridge:0", null)]
    [InlineData("pr:github::5", null)]
    [InlineData("lane:roster", null)]
    [InlineData("title:Fix it", null)]
    public void The_command_line_subject_is_the_relays_typed_object_or_nothing(string spec, string? kind)
    {
        var subject = SessionsFindCommands.Subject(spec);
        Assert.Equal(kind, subject is null ? null : JsonSerializer.SerializeToElement(subject).GetProperty("kind").GetString());
    }

    [Fact]
    public async Task The_command_line_asks_fleet_find_for_a_class_and_typed_subject_and_matches_the_holder()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        JsonElement? asked = null;

        var code = await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--role-class", "builder", "--subject", "pr:github:danswett/agent-bridge:6865", "--json"],
            output, error, "fixture-token", (op, data) =>
            {
                if (op != FleetList.FindOp) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
                asked = JsonSerializer.SerializeToElement(data);
                return Task.FromResult(JsonSerializer.SerializeToElement(new
                {
                    result = "found", fleetScope = "account",
                    session = new { node = Node, machine = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", state = "idle", online = true, trust = LiteFleetRoster.Trust, sessionId = Uuid },
                    seat = new { roleId = RoleSeatId.For("builder-1"), epoch = 2 },
                }));
            });

        Assert.True(code == 0, output.ToString() + error.ToString());
        var request = asked!.Value;
        Assert.Equal("builder", request.GetProperty("roleClass").GetString());
        Assert.Equal(("pr", "github", "danswett/agent-bridge", 6865), (request.GetProperty("subject").GetProperty("kind").GetString(), request.GetProperty("subject").GetProperty("provider").GetString(),
            request.GetProperty("subject").GetProperty("repository").GetString(), request.GetProperty("subject").GetProperty("number").GetInt32()));
        Assert.False(request.TryGetProperty("role", out _) || request.TryGetProperty("sessionId", out _));
        Assert.Equal("found", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("result").GetString());
        Assert.Equal(2, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--role-class", "builder", "--subject", "title:x", "--json"], output, error, "t", (_, _) => throw new NotSupportedException()));
        Assert.Equal(2, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--role-class", "builder", "--subject", "lane:a:b", "--role", "chief"], output, error, "t", (_, _) => throw new NotSupportedException()));
        Assert.Equal(2, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--subject", "lane:a:b"], output, error, "t", (_, _) => throw new NotSupportedException()));
    }
}
