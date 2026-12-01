using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchRegistryOffersTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public void Registry_offers_reuse_installed_tuning_and_only_isolated_pathless_labels_without_history_or_profiles()
    {
        locator.Installed["agency"] = @"C:\fake\agency.cmd";
        var launcher = Launcher(Config(c => c with
        {
            Workspaces = [new("repo", app, true), new("shared", api, false), new(@"C:\private", elsewhere, true),
                new("gone", System.IO.Path.Combine(app, "missing"), true)],
        }));
        var offer = launcher.RegistryLaunchOffers();
        Assert.Equal("copilot", Assert.Single(offer.Agents).Id);
        Assert.Equal("repo", Assert.Single(offer.Workspaces).Label);
        var json = JsonSerializer.SerializeToElement(offer, ProtocolJson.Options);
        Assert.True(FleetLaunchOffers.Valid(json));
        Assert.DoesNotContain(app, json.GetRawText(), StringComparison.OrdinalIgnoreCase);
        probe.Reason = "private legacy conflict";
        Assert.False(launcher.RegistryLaunchOffers().LaunchRequest);
        Assert.Empty(Launcher(Config(c => c with { Workspaces = [new("system", app, true)] }), systemDirectory: _ => true)
            .RegistryLaunchOffers().Workspaces);
        Assert.Empty(starter.Specs);
    }
}
