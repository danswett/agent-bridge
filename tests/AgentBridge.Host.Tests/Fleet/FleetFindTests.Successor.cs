using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Relay;
using Xunit;

// Owner S54: with followSuccessor an exact id proven ended is answered by the one session that declares it replaced it.
public sealed partial class FleetFindTests
{
    const string X = "aaaaaaaa-0000-4000-8000-000000000001", Y = "bbbbbbbb-0000-4000-8000-000000000002", Z = "cccccccc-0000-4000-8000-000000000003";

    static FleetSession Row(string id, string state, string? replaces = null) =>
        new("agent_bridge_" + id.Replace("-", "")[..16], "Session", state, Started, SessionId: id) { Replaces = replaces };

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

    // Pins today's documented limit (Eng R7b ruling on #8236): each row carries one replaces id and a removed session leaves the
    // published snapshot, so once Y in X->Y->Z is gone X no longer reaches Z. Slice D (replacesChain) lifts it; flip this then.
    [Fact]
    public async Task Removing_the_middle_of_a_chain_leaves_the_first_id_not_found_until_slice_D()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var source = new FleetPublisherTests.Source
        { Sessions = [FleetPublisherTests.NewSession(1) with { Id = Y }, FleetPublisherTests.NewSession(2) with { Id = Z }] };
        var registry = new SessionRegistry(TimeProvider.System);
        var publisher = new FleetPublisher(source, "fixture", replaces: (id, _) => id == Y ? X : id == Z ? Y : null);
        async Task Publish() => Assert.True(await publisher.PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account-a", "fixture", record));
            return Task.CompletedTask;
        }, force: true, relaySupportsSessionId: true, relaySupportsReplaces: true));
        var op = new FleetList(store, new RegistryRoster(registry, "account-a"), audit: new AgentAuditLog(root))
        { LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };

        await Publish();
        Assert.Equal(Y, Text((await Follow(op, X)).GetProperty("session"), "sessionId"));

        source.Sessions = [FleetPublisherTests.NewSession(2) with { Id = Z }];
        await Publish();
        Assert.Equal("notFound", Text(await Follow(op, X), "result"));
        var fromY = await Follow(op, Y);
        Assert.Equal((Z, Y), (Text(fromY.GetProperty("session"), "sessionId"), Text(fromY, "redirectedFrom")));
    }
}
