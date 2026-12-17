using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetListTests
{
    // #7654 (ui.md §6.6.1 rule 4): each online machine's Can run, exactly as its signed offer lists it, with the record's time and a
    // stale mark; shown even where launch requests are off (it is what the host can run, not a launch). An offline machine, one with no
    // record of its own, no offer or an invalid one is left out (not reported), and workspaces never appear.
    [Fact]
    public async Task Can_run_lists_each_online_machines_agents_from_its_signed_offer_only()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var off = Body("""{"v":1,"launchRequest":false,"agents":[{"id":"claude","models":[],"efforts":[],"contexts":["1m"]}],"workspaces":[]}""");
        roster.Machines =
        [
            Offering(),
            Offering() with { Id = OtherDevice, Order = ("aaaaaaaaaaaaaaaa", 1, Started), Launch = off },
            Offering() with { Id = new string('c', 32), Online = false },
            Offering() with { Id = new string('d', 32), Launch = null },
            Offering() with { Id = new string('e', 32), Launch = Body("""{"v":1,"launchRequest":true,"agents":[],"workspaces":[],"path":"private"}""") },
            Offering() with { Id = new string('f', 32), HasRegistryRecord = false },
        ];
        var reply = JsonSerializer.SerializeToElement(await OptionsOp().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("""{"canRun":true}""")), ProtocolJson.Options);
        var expected = new[] { (Device, Started.AddSeconds(90), (bool?)null), (OtherDevice, Started, true) }.OrderBy(m => m.Item1, StringComparer.Ordinal).ToArray();
        var machines = reply.GetProperty("machines").EnumerateArray().ToArray();
        Assert.Equal(expected.Select(m => m.Item1), machines.Select(m => m.GetProperty("machine").GetString()));
        Assert.Equal(expected.Select(m => (m.Item2, m.Item3)), machines.Select(m => (m.GetProperty("observedAt").GetDateTimeOffset(),
            m.TryGetProperty("stale", out var stale) ? stale.GetBoolean() : (bool?)null)));
        var byId = machines.ToDictionary(m => m.GetProperty("machine").GetString()!);
        Assert.Equal("""[{"id":"copilot","models":["gpt-6.1-sol"],"efforts":["high"],"contexts":[]}]""", byId[Device].GetProperty("agents").GetRawText());
        Assert.Equal("""[{"id":"claude","models":[],"efforts":[],"contexts":["1m"]}]""", byId[OtherDevice].GetProperty("agents").GetRawText());
        Assert.DoesNotContain("repo", reply.GetRawText());
        Assert.DoesNotContain("private", reply.GetRawText());
        Assert.Single(audited);
    }

    // #7935 review: two dozen near-4 KiB offers are over one transport message, so the answer is paged by machine and every page fits.
    [Fact]
    public async Task Can_run_is_paged_so_every_answer_fits_one_message_and_the_pages_list_each_machine_once()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var models = Enumerable.Range(0, 60).Select(i => $"model-{i:D2}-" + new string('x', 48)).ToArray();
        var offer = JsonSerializer.SerializeToElement(new FleetLaunchOffer(1, true, [new("copilot", models, ["high"], [])], []), ProtocolJson.Options);
        Assert.True(FleetLaunchOffers.Valid(offer));
        var ids = Enumerable.Range(1, 24).Select(i => i.ToString("x32")).ToArray();
        roster.Machines = [.. ids.Select(id => Offering() with { Id = id, Launch = offer })];
        var seen = new List<string>();
        string? cursor = null;
        // A script's read is measured again, with the longest request id, before it is answered: every page must pass that too.
        var script = new Chan();
        store.Accept(script, store.MintScript("can-run").Credential);
        for (var pages = 0; ; pages++)
        {
            Assert.True(pages < 24);
            var reply = JsonSerializer.SerializeToElement(await OptionsOp().HandleAsync(script,
                Body(cursor is null ? """{"canRun":true}""" : $$"""{"canRun":true,"cursor":"{{cursor}}"}""")), ProtocolJson.Options);
            Assert.True(ProtocolJson.ByteCount(new { re = long.MinValue, ok = true, result = reply }) <= AgentBridge.Transport.SecureChannel.MaxMessageBytes);
            seen.AddRange(reply.GetProperty("machines").EnumerateArray().Select(m => m.GetProperty("machine").GetString()!));
            if (!reply.TryGetProperty("next", out var next)) { Assert.True(pages > 0); break; }
            cursor = next.GetString();
        }
        Assert.Equal(ids, seen);
    }

    [Theory]
    [InlineData("""{"canRun":false}""")]
    [InlineData("""{"canRun":"yes"}""")]
    [InlineData("""{"canRun":true,"page":{}}""")]
    [InlineData("""{"canRun":true,"canRun":true}""")]
    [InlineData("""{"canRun":true,"cursor":"desk"}""")]
    public async Task Invalid_or_mixed_can_run_selectors_never_read_the_registry(string json)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OptionsOp().HandleAsync(Hello(AgentProtocol.ScopeRead), Body(json)));
        Assert.Equal("refused: fleet.list canRun takes only canRun: true, and the cursor its last page gave", error.Message);
        Assert.Empty(roster.SeenFresh);
    }
}
