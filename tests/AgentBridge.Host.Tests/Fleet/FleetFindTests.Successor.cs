using System.Text.Json;
using AgentBridge.Host.Fleet;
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
    }
}
