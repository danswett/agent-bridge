using System.Text.Json;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchRegistryOffersTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Fact]
    public async Task Native_readiness_preserves_the_existing_folder_trust_busy_hold_without_a_relay()
    {
        starter.Registers = false;
        var launcher = Launcher(Config());
        Assert.True(launcher.RegistryLaunchReady);
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?", "\u276f 1. Yes",
            "  2. Yes, and remember this folder for future sessions", "  3. No (Esc)"];
        var first = await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Workspace = "App", Prompt = "fixture" }, "fixture");
        Assert.Equal(LaunchOutcome.Unconfirmed, first.Outcome);
        Assert.NotNull((await launcher.OptionsAsync()).Busy);
        Assert.False(launcher.RegistryLaunchReady);
        screens.Rows = CopilotReady;
        starter.Register(Assert.Single(starter.Specs));
        await WaitAsync(() => Task.FromResult(launcher.RegistryLaunchReady));
        Assert.Empty(screens.Typed);
    }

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
