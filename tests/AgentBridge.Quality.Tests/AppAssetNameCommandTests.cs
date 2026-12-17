namespace AgentBridge.Quality.Tests;

public sealed class AppAssetNameCommandTests
{
    [Theory]
    [InlineData("--runtime", "win-x64", "win-x64 win x64")]
    [InlineData("--runtime", "win-arm64", "win-arm64 win-arm64 arm64")]
    [InlineData("--channel", "win", "win-x64 win x64")]
    [InlineData("--channel", "win-arm64", "win-arm64 win-arm64 arm64")]
    public void Runtime_and_channel_queries_preserve_the_legacy_x64_feed(string option, string value, string expected)
        => Query(["channel", option, value], 0, expected);

    [Theory]
    [InlineData("win", "Full", "AgentBridgeApp-0.1.600-full.nupkg")]
    [InlineData("win", "Delta", "AgentBridgeApp-0.1.600-delta.nupkg")]
    [InlineData("win", "Installer", "Slipgates-win-Setup.exe")]
    [InlineData("win", "Portable", "Slipgates-win-Portable.zip")]
    [InlineData("win-arm64", "Full", "AgentBridgeApp-0.1.600-win-arm64-full.nupkg")]
    [InlineData("win-arm64", "Delta", "AgentBridgeApp-0.1.600-win-arm64-delta.nupkg")]
    [InlineData("win-arm64", "Installer", "Slipgates-win-arm64-Setup.exe")]
    [InlineData("win-arm64", "Portable", "Slipgates-win-arm64-Portable.zip")]
    public void Both_channels_and_all_asset_types_match_the_existing_public_names(string channel, string type, string expected)
        => Query(["name", "--channel", channel, "--type", type, "--version", "0.1.600", "--product-name", "Slipgates"], 0, expected);

    [Theory]
    [InlineData("Full", "--version", "0.1.600-beta.2+build.7", "AgentBridgeApp-0.1.600-beta.2+build.7-full.nupkg")]
    [InlineData("delta", "--version", "0.1.600", "AgentBridgeApp-0.1.600-delta.nupkg")]
    [InlineData("Installer", "--product-name", "Product, with spaces", "Product, with spaces-win-Setup.exe")]
    [InlineData("Portable", "--product-name", "Different brand", "Different brand-win-Portable.zip")]
    public void Package_names_ignore_branding_and_public_names_use_the_explicit_product(string type, string option, string value, string expected)
        => Query(["name", "--channel", "win", "--type", type, option, value], 0, expected);

    [Theory]
    [InlineData("0.1.600-beta..2")]
    [InlineData("0.1.600-beta.")]
    [InlineData("0.1.600-.beta")]
    [InlineData("0.1.600+build..7")]
    [InlineData("0.1.600+build.")]
    [InlineData("0.1.600+.build")]
    [InlineData("0.1.600-beta.2+build.")]
    [InlineData("0.1.600-beta..2+build.7")]
    public void Empty_prerelease_or_build_identifiers_return_the_safe_version_error(string version)
    {
        Query(["name", "--channel", "win", "--type", "Full", "--version", version],
            2, "app-asset-name: error: invalid package version.");
        Query(["name", "--channel", "win-arm64", "--type", "Delta", "--version", version],
            2, "app-asset-name: error: invalid package version.");
    }

    [Theory]
    [InlineData("win", "Full", "0.1.600-beta.2", "AgentBridgeApp-0.1.600-beta.2-full.nupkg")]
    [InlineData("win-arm64", "Delta", "0.1.600+build.7", "AgentBridgeApp-0.1.600+build.7-win-arm64-delta.nupkg")]
    [InlineData("win", "Delta", "0.1.600-beta-rc.2+build-id.7", "AgentBridgeApp-0.1.600-beta-rc.2+build-id.7-delta.nupkg")]
    [InlineData("win-arm64", "Full", "0.1.600--+--", "AgentBridgeApp-0.1.600--+---win-arm64-full.nupkg")]
    public void Nonempty_prerelease_and_build_identifiers_are_preserved_in_package_names(string channel, string type, string version, string expected)
        => Query(["name", "--channel", channel, "--type", type, "--version", version], 0, expected);

    [Theory]
    [InlineData("win", "AgentBridgeApp-0.1.600-full.nupkg", 0, "0.1.600")]
    [InlineData("win-arm64", "AgentBridgeApp-0.1.600-win-arm64-full.nupkg", 0, "0.1.600")]
    [InlineData("win", "AGENTBRIDGEAPP-0.1.600-FULL.NUPKG", 0, "0.1.600")]
    [InlineData("win", "AgentBridgeApp-0.1.600-win-arm64-full.nupkg", 1, "no-match")]
    [InlineData("win-arm64", "AgentBridgeApp-0.1.600-full.nupkg", 1, "no-match")]
    [InlineData("win", "AgentBridgeApp-0.1.600-delta.nupkg", 1, "no-match")]
    [InlineData("win", "Slipgates-win-Setup.exe", 1, "no-match")]
    [InlineData("win", "AgentBridgeApp-0.1.600-beta-full.nupkg", 1, "no-match")]
    [InlineData("win", "AgentBridgeApp-0.1.600.1-full.nupkg", 1, "no-match")]
    [InlineData("win", "Other-0.1.600-full.nupkg", 1, "no-match")]
    [InlineData("win", "AgentBridgeApp-0.1.600-full.nupkg\n", 2, "app-asset-name: error: invalid name input.")]
    [InlineData("win", "AgentBridgeApp-0.1.99999999999999999999-full.nupkg", 2, "app-asset-name: error: invalid full-package version.")]
    public void Full_version_queries_never_parse_another_channel_or_asset_type(string channel, string name, int code, string expected)
        => Query(["full-version", "--channel", channel, "--file-name", name], code, expected);

    [Theory]
    [InlineData()]
    [InlineData("fixture-secret")]
    [InlineData("channel", "--runtime", "linux-x64")]
    [InlineData("channel", "--channel", "WIN")]
    [InlineData("channel", "--runtime", "win-x64", "--channel", "win")]
    [InlineData("channel", "--runtime", "win-x64", "--runtime", "win-arm64")]
    [InlineData("channel", "--runtime")]
    [InlineData("channel", "--runtime", "--help")]
    [InlineData("channel", "--runtime", "")]
    [InlineData("channel", "--files", "fixture-secret")]
    [InlineData("name", "--channel", "unknown", "--type", "Full", "--version", "0.1.600")]
    [InlineData("name", "--channel", "win", "--type", "unknown")]
    [InlineData("name", "--channel", "win", "--type", "Full")]
    [InlineData("name", "--channel", "win", "--type", "Installer")]
    [InlineData("name", "--channel", "win", "--type", "Full", "--version", "fixture-secret")]
    [InlineData("name", "--channel", "win", "--type", "Full", "--version", "0.1.600\n")]
    [InlineData("name", "--channel", "win", "--type", "Installer", "--product-name", "..\\fixture-secret")]
    [InlineData("full-version", "--channel", "win", "--file-name", "..\\fixture-secret")]
    public void Invalid_queries_are_visible_safe_errors_not_success_or_echoed_input(params string[] args)
    {
        using var output = new StringWriter();
        Assert.Equal(2, Program.Run(["app-asset-name", .. args], output));
        Assert.StartsWith("app-asset-name: error:", output.ToString());
        Assert.DoesNotContain("fixture-secret", output.ToString());
    }

    [Theory]
    [InlineData("-h")]
    [InlineData("--help")]
    public void Dedicated_help_is_available_without_reading_the_catalog(string option)
    {
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["app-asset-name", option], output));
        Assert.Contains("explicit product name", output.ToString());
    }

    [Fact]
    public void Oversized_values_are_refused_before_naming()
        => Query(["name", "--channel", "win", "--type", "Installer", "--product-name", new string('x', 513)],
            2, "app-asset-name: error: expected unique query options with nonempty values.");

    static void Query(string[] args, int code, string expected)
    {
        using var output = new StringWriter();
        Assert.Equal(code, Program.Run(["app-asset-name", .. args], output));
        Assert.Equal(expected + Environment.NewLine, output.ToString());
    }
}
