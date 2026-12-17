using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed partial class FleetListTests
{
    FleetList OptionsOp() => Op(static _ => true);

    FleetMachine Offering() => new(Device, true, [], HasRegistryRecord: true, Order: ("aaaaaaaaaaaaaaaa", 1, Started.AddSeconds(90)))
    { Launch = JsonSerializer.SerializeToElement(new FleetLaunchOffer(1, true, [new("copilot", ["gpt-6.1-sol"], ["high"], [])], [new("repo")]), ProtocolJson.Options) };

    [WindowsFact("Fleet reads use Windows credential attribution")]
    public async Task Script_options_use_the_existing_read_scope_without_granting_another_operation()
    {
        roster.Machines = [Offering()];
        var channel = new Chan();
        store.Accept(channel, store.MintScript("options").Credential);
        var op = OptionsOp();
        var reply = JsonSerializer.SerializeToElement(await op.HandleAsync(channel, Body($$"""{"launchOptions":"{{Device}}","fresh":true}""")), ProtocolJson.Options);
        Assert.Equal("found", reply.GetProperty("result").GetString());
        Assert.Equal(Device, reply.GetProperty("machine").GetString());
        Assert.True(reply.GetProperty("launch").GetProperty("launchRequest").GetBoolean());
        Assert.True(Assert.Single(roster.SeenFresh));
        Assert.Single(audited);
        Assert.Throws<InvalidOperationException>(() => store.CheckScriptOperation(channel, LaunchProtocol.Options));
        Assert.Throws<InvalidOperationException>(() => store.CheckScriptOperation(channel, LaunchProtocol.Launch));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("offline")]
    [InlineData("missing")]
    [InlineData("stale")]
    [InlineData("duplicate")]
    [InlineData("unavailable")]
    [InlineData("malformed")]
    public async Task Options_never_guess_for_an_unknown_offline_stale_or_missing_offer(string condition)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var machine = Offering();
        machine = condition switch
        {
            "unknown" => machine with { Id = OtherDevice },
            "offline" => machine with { Online = false },
            "missing" => machine with { Launch = null },
            "stale" => machine with { Order = ("aaaaaaaaaaaaaaaa", 1, Started) },
            "unavailable" => machine with { Launch = Body("""{"v":1,"launchRequest":false,"agents":[],"workspaces":[]}""") },
            "malformed" => machine with { Launch = Body("""{"v":1,"launchRequest":true,"agents":[],"workspaces":[],"path":"private"}""") },
            _ => machine,
        };
        roster.Machines = condition == "duplicate" ? [machine, machine] : [machine];
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => OptionsOp().HandleAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"launchOptions":"{{Device}}"}""")));
        Assert.Contains("refused:", error.Message);
        Assert.DoesNotContain("private", error.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Options_finish_credential_and_snapshot_fences_before_releasing_any_offer(bool revoke)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = [Offering()];
        var channel = new Chan();
        store.Accept(channel, store.MintScript("options").Credential);
        roster.Completion = build =>
        {
            if (revoke) { store.RevokeScript("options"); return build(); }
            throw new InvalidOperationException("refused: registry generation changed");
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => OptionsOp().HandleAsync(channel, Body($$"""{"launchOptions":"{{Device}}"}""")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Options_refuse_busy_or_unknown_native_readiness_after_the_registry_read(bool unknown)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = [Offering()];
        var op = Op(unknown ? null : id =>
        {
            Assert.Equal(Device, id);
            Assert.Single(roster.SeenFresh);
            return false;
        });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"launchOptions":"{{Device}}"}""")));
        Assert.Contains("refused:", error.Message);
        Assert.Single(audited);
    }

    [Theory]
    [InlineData("""{"launchOptions":"host-name"}""")]
    [InlineData("""{"launchOptions":null}""")]
    [InlineData("""{"launchOptions":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","page":{}}""")]
    [InlineData("""{"launchOptions":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","launchOptions":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""")]
    public async Task Invalid_or_mixed_options_selectors_never_read_the_registry(string json)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Assert.ThrowsAsync<InvalidOperationException>(() => OptionsOp().HandleAsync(Hello(AgentProtocol.ScopeRead), Body(json)));
        Assert.Empty(roster.SeenFresh);
    }
}
