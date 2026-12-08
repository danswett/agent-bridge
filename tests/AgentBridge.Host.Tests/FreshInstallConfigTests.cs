using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

// #5883: a fresh install is seeded with lane delivery on; an upgraded profile's file is never written but reads on too unless
// it says false (#6160), and the kill still wins.
public sealed class FreshInstallConfigTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "fresh-install-" + Guid.NewGuid().ToString("N"));
    public FreshInstallConfigTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    string Config => Path.Combine(root, HostSettings.FileName);

    [Fact]
    public void A_fresh_profile_gets_lane_delivery_on_with_messaging_explicitly_on()
    {
        Assert.True(FreshInstallConfig.SeedIfFresh(root));
        var settings = HostSettings.CurrentAgentMessaging(root);
        Assert.True(settings.LaneDelivery);
        Assert.True(settings.RemoteEnabled);
        Assert.False(settings.AllowAllTargets);
        Assert.True(settings.AllowAllLaunchedTargets);
        Assert.False(settings.ClaudeBusyQueue);
        Assert.Null(HostSettings.Load(root).Problem);
        Assert.True(LiteKill.IsOn(root));
    }

    [Theory]
    [InlineData("key.json")]
    [InlineData("device-key.json")]
    [InlineData("device-key.dpapi")]
    [InlineData("account.json")]
    [InlineData(LiteKill.FileName)]
    [InlineData("intake.json")]
    [InlineData("migration.json")]
    public void An_upgraded_profile_without_a_config_file_is_left_alone_and_lane_delivery_is_on_like_a_fresh_install(string marker)
    {
        File.WriteAllText(Path.Combine(root, marker), "{}");
        Assert.False(FreshInstallConfig.SeedIfFresh(root));
        Assert.False(File.Exists(Config));
        // #6160: the read default, not a write, gives an upgraded host the same host queue a fresh install has.
        Assert.True(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
    }

    [Theory]
    [InlineData("""{"version":1,"agentMessaging":{"remote":"own-account","laneDelivery":false}}""")]
    [InlineData("""{"version":1,"agentMessaging":{"remote":"own-account","laneDelivery":true}}""")]
    [InlineData("""{"version":1,"name":"kept"}""")]
    public void An_existing_config_keeps_its_stored_value_byte_for_byte(string json)
    {
        File.WriteAllText(Config, json);
        var before = HostSettings.CurrentAgentMessaging(root).LaneDelivery;
        Assert.False(FreshInstallConfig.SeedIfFresh(root));
        Assert.Equal(json, File.ReadAllText(Config));
        Assert.Equal(before, HostSettings.CurrentAgentMessaging(root).LaneDelivery);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("default", true)]
    [InlineData("shadow", false)]
    public void Serve_seeds_only_the_default_profile(string? profile, bool seeded)
    {
        Assert.Equal(seeded, FreshInstallConfig.SeedForServe(profile, root));
        Assert.Equal(seeded, File.Exists(Config));
        Assert.True(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
    }

    [Fact]
    public void A_write_that_cannot_happen_leaves_no_file_and_the_default_on()
    {
        var said = new List<string>();
        using (HostConfigFile.Lock(root)) { Assert.False(FreshInstallConfig.SeedIfFresh(root, said.Add)); }
        Assert.False(File.Exists(Config));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        Assert.Contains(said, line => line.Contains("not seeded"));
        Assert.True(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
    }

    [Fact]
    public void Seeding_again_changes_nothing()
    {
        Assert.True(FreshInstallConfig.SeedIfFresh(root));
        var first = File.ReadAllText(Config);
        Assert.False(FreshInstallConfig.SeedIfFresh(root));
        Assert.Equal(first, File.ReadAllText(Config));
    }

    [Fact]
    public void The_kill_switch_still_turns_lane_delivery_off_on_a_fresh_install()
    {
        Assert.True(FreshInstallConfig.SeedIfFresh(root));
        new LiteKill(root).Kill();
        Assert.False(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
        Assert.False(LiteKill.IsOn(root));
        // Unsetting the "off" the kill wrote does not bring it back: the seeded scope is not the person's explicit remote on.
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agentMessaging.remote"], root, TextWriter.Null, TextWriter.Null));
        Assert.False(LiteKill.IsOn(root));
    }

    [Fact]
    public void A_person_can_still_turn_lane_delivery_off_after_a_fresh_install()
    {
        Assert.True(FreshInstallConfig.SeedIfFresh(root));
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.laneDelivery", "false"], root, TextWriter.Null, TextWriter.Null));
        Assert.False(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
    }
}
