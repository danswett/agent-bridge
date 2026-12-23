using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// #4972 R4a-0: agents.roster.shareMetadata is the person's consent to publish session metadata groups. Off unless the
// person states it true at the machine; read fresh; no agent-reachable path sets it.
public sealed class RosterShareMetadataTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("ab-share-metadata-").FullName;
    public void Dispose() => Directory.Delete(root, true);

    [Theory]
    [InlineData("""{"version":1}""", false)]
    [InlineData("""{"agents":{}}""", false)]
    [InlineData("""{"agents":{"roster":{}}}""", false)]
    [InlineData("""{"agents":{"roster":{"shareMetadata":false}}}""", false)]
    [InlineData("""{"agents":{"roster":{"shareMetadata":null}}}""", false)]
    [InlineData("""{"agents":{"roster":{"shareMetadata":true}}}""", true)]
    [InlineData("""{"agents":{"restrictions":"on","roster":{"shareMetadata":true}}}""", true)]
    public void Only_a_stated_true_shares(string config, bool on)
    {
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        Assert.Equal((null, on), (HostSettings.CurrentAgents(root).Problem, HostSettings.CurrentAgents(root).Policy.RosterShareMetadata));
    }

    [Theory]
    [InlineData("""{"agents":{"roster":{"shareMetadata":"true"}}}""")]
    [InlineData("""{"agents":{"roster":{"shareMetadata":1}}}""")]
    [InlineData("""{"agents":{"roster":true}}""")]
    [InlineData("""{"agents":{"roster":{"shareMetadata":true,"share":true}}}""")]
    [InlineData("""{"agents":{"roster":{"share":true,"shareMetadata":true}}}""")]
    [InlineData("""{"agents":null}""")]
    public void A_malformed_or_null_setting_never_shares(string config)
    {
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), config);
        Assert.False(HostSettings.CurrentAgents(root).Policy.RosterShareMetadata);
    }

    [Fact]
    public void A_person_turns_it_on_and_off_at_the_machine_and_it_applies_with_no_restart()
    {
        var output = new StringWriter();
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agents.roster.shareMetadata", "true"], root, output, TextWriter.Null));
        Assert.Contains("no restart is needed", output.ToString());
        Assert.True(HostSettings.CurrentAgents(root) is { Problem: null, Policy.RosterShareMetadata: true });
        Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.roster.shareMetadata"], root, TextWriter.Null, TextWriter.Null));
        Assert.False(HostSettings.CurrentAgents(root).Policy.RosterShareMetadata);
        Assert.Equal(1, ConfigCommands.Run(["config", "set", "agents.roster.shareMetadata", "yes"], root, TextWriter.Null, TextWriter.Null));
        Assert.False(HostSettings.CurrentAgents(root).Policy.RosterShareMetadata);
    }

    // manage.agents.set is the only switch path another device has; it never names this one.
    [Theory]
    [InlineData("""{"shareMetadata":true}""")]
    [InlineData("""{"roster":{"shareMetadata":true}}""")]
    [InlineData("""{"enabled":true,"shareMetadata":true}""")]
    public void The_remote_switch_press_cannot_set_it(string args)
    {
        var (change, reason, _) = ManageAgents.Parse(JsonDocument.Parse(args).RootElement);
        Assert.Null(change);
        Assert.Equal(ManageReason.BadArgs, reason);
    }
}
