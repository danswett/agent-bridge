using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Xunit;

// Owner S54: with followSuccessor an exact id proven ended is answered by the one session that declares it replaced it.
public sealed partial class FleetFindTests
{
    const string X = "aaaaaaaa-0000-4000-8000-000000000001", Y = "bbbbbbbb-0000-4000-8000-000000000002", Z = "cccccccc-0000-4000-8000-000000000003",
        W = "dddddddd-0000-4000-8000-000000000004";

    static FleetSession Row(string id, string state, string? replaces = null, params string[] chain) =>
        new("agent_bridge_" + id.Replace("-", "")[..16], "Session", state, Started, SessionId: id) { Replaces = replaces, ReplacesChain = chain.Length > 0 ? chain : null };

    static FleetMachine On(params FleetSession[] rows) => M("a", true, null, verified: true) with { Sessions = rows };

    Task<JsonElement> Follow(FleetList op, string id, bool follow = true) => Find(op, new { sessionId = id, followSuccessor = follow });

    static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.GetString() : null;

    [Fact]
    public async Task Follow_successor_reaches_the_live_successor_through_ended_ones_and_says_where_from()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var direct = await Follow(Op(On(Row(X, "ended"), Row(Y, "idle", X))), X);
        Assert.Equal(("found", Y, X), (Text(direct, "result"), Text(direct.GetProperty("session"), "sessionId"), Text(direct, "redirectedFrom")));
        var chain = await Follow(Op(On(Row(X, "ended"), Row(Y, "ended", X), Row(Z, "working", Y))), X);
        Assert.Equal(("found", Z, X), (Text(chain, "result"), Text(chain.GetProperty("session"), "sessionId"), Text(chain, "redirectedFrom")));
        // An absent id under full coverage follows too; a live id is answered as itself.
        Assert.Equal(Y, Text((await Follow(Op(On(Row(Y, "idle", X))), X)).GetProperty("session"), "sessionId"));
        var live = await Follow(Op(On(Row(X, "idle"), Row(Y, "idle", X))), X);
        Assert.Equal((X, null), (Text(live.GetProperty("session"), "sessionId"), Text(live, "redirectedFrom")));
    }

    [Fact]
    public async Task Follow_successor_never_guesses()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(X, "ended"), Row(Y, "idle", X))), X, follow: false), "result"));
        Assert.Equal("ambiguous", Text(await Follow(Op(On(Row(X, "ended"), Row(Y, "idle", X), Row(Z, "idle", X))), X), "result"));
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(X, "ended", Y), Row(Y, "ended", X))), X), "result"));
        var untrusted = M("b", true, null) with { Sessions = [Row(Y, "idle", X)] };
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(X, "ended")), untrusted), X), "result"));
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(On()), new { role = "chief", followSuccessor = true }));
        Assert.StartsWith("refused: fleet.find followSuccessor", refusal.Message);
        // A custody holder is held, never routed elsewhere (#6865), so it is never followed to a successor either.
        refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(On()), new { roleClass = "builder", subject = Pr, followSuccessor = true }));
        Assert.StartsWith("refused: fleet.find followSuccessor", refusal.Message);
    }

    // Slice D (Eng R7b ruling on #8236): a row's replacesChain names every older id it stands for, so X reaches Z once Y is gone.
    // A live session nearer X still answers first, and two lines descending from X stay ambiguous.
    [Fact]
    public async Task Follow_successor_reaches_through_a_published_chain_and_still_never_guesses()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var gone = await Follow(Op(On(Row(Z, "idle", Y, Y, X))), X);
        Assert.Equal(("found", Z, X), (Text(gone, "result"), Text(gone.GetProperty("session"), "sessionId"), Text(gone, "redirectedFrom")));
        Assert.Equal(Y, Text((await Follow(Op(On(Row(Y, "idle", X), Row(Z, "idle", Y, Y, X))), X)).GetProperty("session"), "sessionId"));
        Assert.Equal("ambiguous", Text(await Follow(Op(On(Row(W, "idle", X), Row(Z, "idle", Y, Y, X))), X), "result"));
        var untrusted = M("b", true, null) with { Sessions = [Row(Z, "idle", Y, Y, X)] };
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(X, "ended")), untrusted), X), "result"));
    }

    // #8610 review: two lineages that name each other are a cycle, refused, never pruned away so a third row answers alone;
    // and a compressed chain is charged its full distance against the eight-hop cap.
    [Fact]
    public async Task Follow_successor_refuses_a_cycle_across_lineages_and_counts_compressed_hops()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(Y, "idle", Z, Z, X), Row(Z, "idle", Y, Y, X), Row(W, "idle", X))), X), "result"));
        // A live row a candidate's chain names is in the graph even when it does not succeed X itself: Y replaces Z replaces Y.
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(Z, "idle", Y, Y, X), Row(Y, "idle", Z))), X), "result"));
        static string S(int n) => $"{n:x8}-0000-4000-8000-000000000000";
        FleetSession Last(int hops) => Row(S(hops), "idle", S(hops - 1), [.. Enumerable.Range(1, hops - 1).Reverse().Select(S)]);
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(S(1), "ended", X), Last(9))), X), "result"));
        var eight = await Follow(Op(On(Row(S(1), "ended", X), Last(8))), X);
        Assert.Equal(("found", S(8)), (Text(eight, "result"), Text(eight.GetProperty("session"), "sessionId")));
    }

    // #8610 review: with X and Y gone, Z's chain [Y, X] must not hide W, which an older host published with replaces Y only:
    // Y forked, so X is ambiguous as it is hop by hop. A row descending from Z through Y is Z's line, not a fork.
    [Fact]
    public async Task Follow_successor_sees_a_fork_at_an_id_a_compressed_chain_skips()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var fork = await Follow(Op(On(Row(Z, "idle", Y, Y, X), Row(W, "idle", Y))), X);
        Assert.Equal("ambiguous", Text(fork, "result"));
        Assert.Equal([Z, W], fork.GetProperty("candidates").EnumerateArray().Select(c => Text(c, "sessionId")!).Order(StringComparer.Ordinal));
        var line = await Follow(Op(On(Row(Z, "ended", Y, Y, X), Row(W, "idle", Z, Z, Y))), X);
        Assert.Equal(("found", W), (Text(line, "result"), Text(line.GetProperty("session"), "sessionId")));
    }

    // #8610 review: W's chain [Z, Y, X] makes a live Z (published by an older host with replaces Y only) the nearer session, so X
    // answers Z, not W; and a chain's order is a link even for an id with no row: W [Z, Y, X] with Y replacing Z is a cycle.
    [Fact]
    public async Task Follow_successor_stops_at_a_published_intermediate_and_sees_a_cycle_through_a_missing_one()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var mixed = await Follow(Op(On(Row(Z, "idle", Y), Row(W, "idle", Z, Z, Y, X))), X);
        Assert.Equal(("found", Z, X), (Text(mixed, "result"), Text(mixed.GetProperty("session"), "sessionId"), Text(mixed, "redirectedFrom")));
        Assert.Equal("notFound", Text(await Follow(Op(On(Row(W, "idle", Z, Z, Y, X), Row(Y, "idle", Z))), X), "result"));
    }

    // #8610 review: the cycle check visits each row and edge once; peeling one leaf per pass made a long chain quadratic.
    [Fact]
    public void The_lineage_cycle_check_is_linear_in_a_long_chain()
    {
        static string S(int n) => $"{n:x8}-0000-4000-8000-000000000000";
        var rows = Enumerable.Range(1, 30_000).Select(n => (S(n), (IReadOnlyList<string>)(n == 1 ? [X] : [S(n - 1), X]))).ToList();
        var ids = rows.Select(r => r.Item1).ToHashSet(StringComparer.Ordinal);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(FleetList.LineagesCycle(rows, ids));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"took {clock.Elapsed}");
        rows.Add((X, (IReadOnlyList<string>)[S(30_000)]));
        ids.Add(X);
        Assert.True(FleetList.LineagesCycle(rows, ids));
    }

    // #8610 review: a published chain that fails validation must not leave its replaces standing as a one-hop lineage.
    [Fact]
    public void A_row_whose_chain_is_invalid_succeeds_nothing()
    {
        FleetSession Read(object row) => RelayFleetRoster.ReadMachine("a", Body(new { online = true }), Body(new { sessions = new[] { row } }), null, null, null).Sessions[0];
        var since = Started.ToString("O");
        Assert.Equal([X], Read(new { node = "n1", since, sessionId = Z, replaces = X }).Lineage);
        Assert.Empty(Read(new { node = "n1", since, sessionId = Z, replaces = X, replacesChain = new[] { Y, X } }).Lineage);
        Assert.Empty(Read(new { node = "n1", since, sessionId = Z, replaces = X, replacesChain = new[] { X } }).Lineage);
        Assert.Empty(Read(new { node = "n1", since, sessionId = Z, replaces = X, replacesChain = "nope" }).Lineage);
        Assert.Equal([X, Y], Read(new { node = "n1", since, sessionId = Z, replaces = X, replacesChain = new[] { X, Y } }).Lineage);
    }

    sealed class FencedRoster(FleetMachine machine) : IScopedFleetRoster
    {
        public readonly List<bool> Fresh = [];
        public Func<Func<object>, object>? Completion;
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>([machine]);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        { Fresh.Add(RegistryReads.FreshRequested); return Task.FromResult(new FleetRosterSnapshot("account-a", [machine]) { Completion = Completion }); }
    }

    // #8610 review: the lineage a launch records is read fresh and through the snapshot's completion fence, failing open to none.
    [Fact]
    public async Task A_launch_reads_the_lineage_fresh_and_through_the_completion_fence()
    {
        var roster = new FencedRoster(On(Row(Y, "idle", X)));
        var lines = new List<string>();
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root)) { LogLookup = lines.Add };
        Assert.Equal([X], await op.LineageAsync(Y, CancellationToken.None));
        Assert.Equal([true], roster.Fresh);
        Assert.Empty(lines);
        roster.Completion = _ => throw new InvalidOperationException("refused: notSameAccount: changed");
        Assert.Empty(await op.LineageAsync(Y, CancellationToken.None));
        Assert.False(RegistryReads.FreshRequested);
        // #8610 review: a failed read is still no lineage, but says so by type, never by its message.
        Assert.Equal(["fleet.lineage outcome=failed:InvalidOperationException"], lines);
    }

    [Fact]
    public void A_launch_inherits_the_replaced_rows_own_chain_from_trusted_live_rows_only()
    {
        var snapshot = new FleetRosterSnapshot("account-a", [On(Row(Y, "idle", X), Row(Z, "idle", Y, Y, X)),
            M("b", true, null) with { Sessions = [Row(W, "idle", Z)] }]);
        Assert.Equal([X], FleetList.LineageOf(snapshot, Y));
        Assert.Equal([Y, X], FleetList.LineageOf(snapshot, Z));
        Assert.Empty(FleetList.LineageOf(snapshot, W));
        Assert.Empty(FleetList.LineageOf(snapshot, X));
        Assert.Equal([Y, X, W], RosterReplaces.Chain(Y, [X, W, Y, Z], self: null));
        Assert.Null(RosterReplaces.Chain(Y, [Z, X], self: Z));
        Assert.Null(RosterReplaces.Chain(Y, [X, W], self: Y));
        Assert.Null(RosterReplaces.Chain("not-a-session", [X, W], self: null));
        Assert.Equal(RosterReplaces.MaxChain, RosterReplaces.Chain(Y, Enumerable.Range(1, 20).Select(n => $"{n:x8}-0000-4000-8000-000000000000"), null)!.Count);
    }

    // The X->Y->Z lifecycle through the real publisher and relay registry: Z's launch recorded [Y, X], so removing Y keeps X
    // reaching Z; a relay without rosterReplacesChainV1 never sees the chain and keeps the single-hop limit.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Removing_the_middle_of_a_chain_keeps_the_first_id_reaching_the_live_session(bool relayTakesChain)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var source = new FleetPublisherTests.Source
        { Sessions = [FleetPublisherTests.NewSession(1) with { Id = Y }, FleetPublisherTests.NewSession(2) with { Id = Z }] };
        var registry = new SessionRegistry(TimeProvider.System);
        var publisher = new FleetPublisher(source, "fixture", replaces: (id, _) => id == Y ? X : id == Z ? Y : null,
            replacesChain: (id, _) => id == Z ? [Y, X] : null);
        async Task Publish() => Assert.True(await publisher.PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account-a", "fixture", record));
            return Task.CompletedTask;
        }, force: true, relaySupportsSessionId: true, relaySupportsReplaces: true, relaySupportsReplacesChain: relayTakesChain));
        var op = new FleetList(store, new RegistryRoster(registry, "account-a"), audit: new AgentAuditLog(root))
        { LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };

        await Publish();
        Assert.Equal(Y, Text((await Follow(op, X)).GetProperty("session"), "sessionId"));

        source.Sessions = [FleetPublisherTests.NewSession(2) with { Id = Z }];
        await Publish();
        var fromX = await Follow(op, X);
        if (relayTakesChain) { Assert.Equal((Z, X), (Text(fromX.GetProperty("session"), "sessionId"), Text(fromX, "redirectedFrom"))); }
        else { Assert.Equal("notFound", Text(fromX, "result")); }
        var fromY = await Follow(op, Y);
        Assert.Equal((Z, Y), (Text(fromY.GetProperty("session"), "sessionId"), Text(fromY, "redirectedFrom")));
    }
}