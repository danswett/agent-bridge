using AgentBridge.Protocol;
using AgentBridge.Relay;
using System.Text.Json;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #6397 Decision 1: the relay admits exactly the catalog's session members, and the catalog changed no verdict.
public sealed class RosterFieldCatalogTests
{
    [Fact]
    public void Relay_session_members_equal_the_catalog()
    {
        var names = RosterFieldCatalog.Fields.Select(f => f.Name).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.True(RosterFields.SessionMembers.SetEquals(names));
        // The members the relay admitted before the catalog, member for member.
        Assert.True(RosterFields.SessionMembers.SetEquals(["id", "node", "name", "state", "since", "sessionId", "sessionRole", "displayRole", "claim",
            "metadata", "fieldObservedAt", "model", "contextUse", "stale", "attention", "openAsks", "unsentLength", "unsentHash", "observedAt",
            "lastReplyAt", "provenance", "senderVerified", "owner", "pr", "finished", "startedAt", "error", "screenIdle", "mainInputReady",
            "screenObservedAt", "compactions", "transcriptBytes", "transcriptBytesUnavailable", "effort", "contextTier",
            // #6398 Decision 3, behind rosterDurableErrorV1.
            "activationId", "errorSupport",
            // #6397 Decision 4, behind rosterWaitV1.
            "wait",
            // Roster cut 7 (#6122), behind rosterExecutionIdentityV1.
            "agentKind", "cliVersion", "hostVersion",
            // Draft-held lanes (Chief m11, messaging), behind rosterLaneHoldV1.
            "laneHold",
            // Roster cut 14 (#5728), behind rosterLastToolV1 and rosterTurnV1.
            "lastTool", "turn",
            // FABLE-TURNS-REVIEW step 2, behind rosterTurnHoldV1.
            "turnHold",
            // The exact session a launch replaces, behind rosterReplacesV1.
            "replaces",
            // Slice D: the replaced session's own lineage, behind rosterReplacesChainV1.
            "replacesChain",
            // Roster cut 16a (#5743), behind rosterStopIntentV1.
            "stopIntent",

            // Roster cut 14 (#5728), behind rosterActivityTimesV1.
            "lastActivityAt", "lastProgressAt",
            // Why a session rings no doorbell (#8544), behind rosterDoorbellV1.
            "doorbell"]));
        Assert.All(RosterFieldCatalog.Fields, f => Assert.Contains(f.Freshness, "ESLVUT"));
        Assert.Equal(1, RosterFieldCatalog.Version);
    }

    [Fact]
    public void Each_group_carries_its_existing_relay_capability()
    {
        var expected = new Dictionary<string, string?>
        {
            ["session"] = null, ["sessionId"] = "rosterSessionId", ["sessionRole"] = "rosterSessionRole", ["displayRole"] = "rosterDisplayRole",
            ["claim"] = "rosterClaimV1", ["metadata"] = "rosterMetadataV1", ["fieldObservedAt"] = "rosterFieldObservedAt",
            ["modelContext"] = "rosterModelContextV1", ["evidence"] = "rosterEvidence", ["laneErrors"] = "registryLaneErrors",
            ["screenProof"] = "rosterScreenProofV1", ["sessionHealth"] = "rosterSessionHealthV1", ["durableError"] = "rosterDurableErrorV1",
            ["wait"] = "rosterWaitV1", ["executionIdentity"] = "rosterExecutionIdentityV1", ["laneHold"] = "rosterLaneHoldV1", ["lastTool"] = "rosterLastToolV1", ["turn"] = "rosterTurnV1", ["turnHold"] = "rosterTurnHoldV1",
            ["replaces"] = "rosterReplacesV1", ["replacesChain"] = "rosterReplacesChainV1", ["stopIntent"] = "rosterStopIntentV1", ["activityTimes"] = "rosterActivityTimesV1", ["doorbell"] = "rosterDoorbellV1",
        };
        var groups = RosterFieldCatalog.Fields.Select(f => f.Group).Distinct().ToDictionary(g => g.Name, g => g.Capability);
        Assert.Equal(expected.OrderBy(p => p.Key), groups.OrderBy(p => p.Key));
    }

    // Verdicts recorded on main before the catalog; a lone surrogate in a base member still throws, as it did.
    [Theory]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", "", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"awaitingAnswer\"", ",\"name\":\"build\",\"sessionRole\":\"lead\",\"displayRole\":\"builder\",\"claim\":\"a#1|b\"", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"prompt\":\"x\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"name\":\"a\\u0007\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"name\":\"\\ud800\"", "throws")]
    [InlineData("\"x\"", "\"working\"", ",\"name\":\"\\ud800\"", "bad-record")]
    [InlineData("\"\\ud800\"", "\"working\"", "", "throws")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"\\ud800\"", "", "throws")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"sessionId\":\"\\ud800\"", "throws")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"sessionRole\":\"boss\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"claim\":\"\\ud800\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"claim\":\"a b\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"model\":\"gpt-5\",\"contextUse\":{\"windowTokens\":1}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"compactions\":-1", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"compactions\":2,\"effort\":\"high\"", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"error\":{\"kind\":\"not-responding\",\"code\":\"lane-parked\",\"reason\":\"foreign-draft\"}", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"error\":{\"kind\":\"other\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"openAsks\":-1", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"screenIdle\":true", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"doorbell\":\"doorbellOff:readerUnproven\"", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"doorbell\":\"off\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"screenIdle\":true,\"mainInputReady\":false,\"screenObservedAt\":\"2026-12-11T00:00:00.000Z\"", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"fieldObservedAt\":{\"state\":\"2026-12-11T00:00:00.000Z\"}", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"fieldObservedAt\":{\"model\":\"2026-12-11T00:00:00.000Z\"}", "bad-record")]
    // #6397 widened stamps: any catalog member the row carries, never an absent, unknown or identity member.
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"compactions\":2,\"fieldObservedAt\":{\"state\":\"2026-12-11T00:00:00.000Z\",\"since\":\"2026-12-11T00:00:00.000Z\",\"compactions\":\"2026-12-11T00:00:00.000Z\"}", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"fieldObservedAt\":{\"state\":\"2026-12-11T00:00:00.000Z\",\"compactions\":\"2026-12-11T00:00:00.000Z\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"fieldObservedAt\":{\"state\":\"2026-12-11T00:00:00.000Z\",\"id\":\"2026-12-11T00:00:00.000Z\"}", "bad-record")]
    // #6398 Decision 3: durable errors need durable-v1 support with an activation; error is null or the closed shape.
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"activationId\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"errorSupport\":\"durable-v1\",\"error\":null", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"activationId\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"errorSupport\":\"durable-v1\",\"error\":{\"kind\":\"error\",\"category\":\"rate\",\"code\":\"rate\",\"since\":\"2026-12-11T00:00:00.000Z\"}", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"activationId\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"errorSupport\":\"durable-v1\",\"error\":{\"kind\":\"error\",\"category\":\"rate\",\"code\":\"auth\",\"since\":\"2026-12-11T00:00:00.000Z\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"activationId\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"errorSupport\":\"unknown\",\"error\":null", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"errorSupport\":\"durable-v1\",\"error\":null", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"error\":{\"kind\":\"error\",\"category\":\"rate\",\"code\":\"rate\",\"since\":\"2026-12-11T00:00:00.000Z\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"metadata\":7", "bad-record")]
    // #6397 Decision 4: a waiting row may say it waits on a form; nothing else carries a wait.
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"waiting\"", ",\"wait\":{\"kind\":\"form\",\"since\":\"2026-12-11T00:00:00Z\"}", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"wait\":{\"kind\":\"form\",\"since\":\"2026-12-11T00:00:00Z\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"awaitingAnswer\"", ",\"wait\":{\"kind\":\"form\",\"since\":\"2026-12-11T00:00:00Z\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"waiting\"", ",\"wait\":{\"kind\":\"tool\",\"since\":\"2026-12-11T00:00:00Z\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"waiting\"", ",\"wait\":{\"kind\":\"form\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"waiting\"", ",\"wait\":{\"kind\":\"form\",\"since\":\"2026-12-11T00:00:00Z\",\"why\":\"x\"}", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"waiting\"", ",\"wait\":null", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e4f506172\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0B1C2D3E-4F50-6172-8394-A5B6C7D8E9F0\"", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":null", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replacesChain\":[\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"]", "ok")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replacesChain\":[\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"]", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replacesChain\":[\"1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"]", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replacesChain\":[\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"]", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replacesChain\":[\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"]", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"sessionId\":\"2b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replacesChain\":[\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"2b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\"]", "bad-record")]
    [InlineData("\"aaaaaaaaaaaaaaaa\"", "\"working\"", ",\"replaces\":\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"replacesChain\":[\"0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0\",\"1B1C2D3E-4F50-6172-8394-A5B6C7D8E9F0\"]", "bad-record")]
    public void Every_vector_keeps_its_verdict(string id, string state, string extra, string verdict)
    {
        var json = $$"""{"v":1,"machine":"m1","epoch":"0123456789abcdef","seq":1,"at":"2026-12-11T00:00:00Z","truncated":false,"sessions":[{"id":{{id}},"node":"agent_bridge_aaaaaaaaaaaaaaaa","state":{{state}},"since":"2026-12-11T00:00:00Z"{{extra}}}]}""";
        using var doc = JsonDocument.Parse(json);
        string got;
        try { got = RosterFields.Check(doc.RootElement, "m1", out _, out _, out _) ?? "ok"; }
        catch (InvalidOperationException) { got = "throws"; }
        Assert.Equal(verdict, got);
    }
    // R-F09 (#6407): the PWA registry reader takes its session members and states from a projection generated from this
    // catalog, so a new admitted column or state can never be refused by a stale hand-kept list.
    internal static string PwaProjection()
    {
        static string List(IEnumerable<string> items) => string.Join(",\n  ", items.Select(i => System.Text.Json.JsonSerializer.Serialize(i)));
        return "// Generated from RosterFieldCatalog and RegistrySessionStates (src/AgentBridge.Protocol); do not edit by hand.\n"
            + "// RosterFieldCatalogTests.The_pwa_projection_matches_the_catalog prints this file when they drift.\n"
            + $"export const sessionMembers = Object.freeze([\n  {List(RosterFieldCatalog.Fields.Select(f => f.Name))},\n]);\n"
            + $"export const sessionStates = Object.freeze([\n  {List(RegistrySessionStates.Known)},\n]);\n";
    }

    [Fact]
    public void The_pwa_projection_matches_the_catalog()
    {
        var actual = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "testdata", "field-catalog.js")).Replace("\r\n", "\n");
        Assert.True(actual == PwaProjection(), "pwa/js/roster/field-catalog.js is stale; replace it with:\n" + PwaProjection());
    }
}