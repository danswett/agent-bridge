using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class HaConnectionControlTests
{
    static string Configure(string folder, bool enabled = true)
    {
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, $$$"""
            {"version":1,"homeAssistant":{"enabled":{{{enabled.ToString().ToLowerInvariant()}}},"baseUrl":"http://ha.fixture.invalid:8123","disposable":true},
             "agentMessaging":{"remote":"own-account"},"permissions":{"remoteApproval":true},"launch":{"enabled":true},"future":{"keep":42}}
            """);
        HaTokenStore.Save(folder, "fixture-token-retained");
        return path;
    }

    // Serve removes the retired section and token before it reads the settings (#7684). Program's top-level code cannot be called from
    // a test, so this pins the call itself.
    [Fact]
    public void Serve_migrates_the_retired_section_before_reading_its_settings()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs")).ReplaceLineEndings("\n");
        var migrate = program.IndexOf("\nif (command == \"serve\") { RetiredConnector.Migrate(serveFolder!, Log); }\n", StringComparison.Ordinal);
        Assert.True(migrate >= 0);
        Assert.True(migrate < program.IndexOf("HostSettings.Load(serveFolder)", StringComparison.Ordinal));
    }

    // Retired (#7684): a config that turns the connector on, with everything it once needed, starts nothing.
    [Fact]
    public async Task An_enabled_config_with_a_token_starts_no_connector()
    {
        using var fixture = new Fixture();
        Configure(fixture.Root);
        await using var source = fixture.Source();
        var settings = HostSettings.Load(fixture.Root).Settings;
        Assert.Null(HaGate.WhyNot(settings.HomeAssistant, true, HaTokenStore.Exists(fixture.Root), true));
        var log = new List<string>();
        Assert.Null(HaRunning.Start(settings, fixture.Root, source, null, () => null, true, "fixture", log.Add));
        Assert.Equal(["the Home Assistant connector is off: it is retired and never starts"], log);
    }

    [Fact]
    public void Serve_removes_the_retired_section_and_token_once_and_keeps_everything_else()
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root);
        var expected = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        expected.Remove(RetiredConnector.Section);
        var log = new List<string>();
        Assert.True(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Equal([RetiredConnector.Removed], log);
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(File.ReadAllText(path))));
        Assert.False(HaTokenStore.Exists(fixture.Root));
        Assert.Null(HostSettings.Load(fixture.Root).Problem);
        Assert.DoesNotContain("fixture-token-retained", string.Join("\n", log));
        var after = File.ReadAllBytes(path);
        Assert.False(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Single(log);
        Assert.Equal(after, File.ReadAllBytes(path));
        Assert.Empty(Directory.GetFiles(fixture.Root, "*.tmp"));
    }

    [Theory]
    [InlineData("""{"version":1,"launch":{"enabled":true}}"""), InlineData("""{"homeAssistant": """), InlineData("[1]"), InlineData(null),
     InlineData("""{"version":1,"future":1,"future":2,"homeAssistant":{"enabled":true}}"""), InlineData("""{"version":1,"future":"\uD800","homeAssistant":{}}""")]
    public void A_config_with_no_section_or_one_it_cannot_rewrite_safely_is_untouched(string? text)
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, HostSettings.FileName);
        if (text is not null) { File.WriteAllText(path, text); }
        var log = new List<string>();
        Assert.False(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Empty(log);
        Assert.Equal(text, File.Exists(path) ? File.ReadAllText(path) : null);
    }

    [Fact]
    public void A_config_held_by_another_writer_is_left_for_the_next_start()
    {
        using var fixture = new Fixture();
        var path = Configure(fixture.Root);
        var before = File.ReadAllBytes(path);
        var log = new List<string>();
        using (HostConfigFile.Lock(fixture.Root)) { Assert.False(RetiredConnector.Migrate(fixture.Root, log.Add)); }
        Assert.Equal([RetiredConnector.Failed], log);
        Assert.Equal(before, File.ReadAllBytes(path));
        Assert.False(HaTokenStore.Exists(fixture.Root));
        Assert.True(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Equal(RetiredConnector.Removed, log[^1]);
    }

    [Fact]
    public void A_token_left_without_its_section_is_still_removed()
    {
        using var fixture = new Fixture();
        HaTokenStore.Save(fixture.Root, "fixture-token-retained");
        var log = new List<string>();
        Assert.True(RetiredConnector.Migrate(fixture.Root, log.Add));
        Assert.Equal([RetiredConnector.Removed], log);
        Assert.False(HaTokenStore.Exists(fixture.Root));
        Assert.False(File.Exists(Path.Combine(fixture.Root, HostSettings.FileName)));
    }
}
