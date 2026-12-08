using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Host.Lite;
using Xunit;

namespace AgentBridge.Host.Tests;

public sealed class LaneDeliveryFlagTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "lane-flag-" + Guid.NewGuid().ToString("N"));
    public LaneDeliveryFlagTests() => Directory.CreateDirectory(root);
    public void Dispose() => Directory.Delete(root, true);

    static bool Lane(string? json)
    {
        if (json is null) { return AgentMessagingSettings.Read(null).Settings.LaneDelivery; }
        using var doc = JsonDocument.Parse(json);
        return AgentMessagingSettings.Read(doc.RootElement).Settings.LaneDelivery;
    }

    // #6160: beta messaging is on by default (#5879), so an upgraded host whose config never named the key gets the host queue
    // a fresh install gets; only a person's explicit false, or messaging itself off, keeps it off.
    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"remote":"own-account"}""")]
    [InlineData("""{"scope":"same-person"}""")]
    [InlineData("""{"laneDelivery":true}""")]
    public void Lane_delivery_is_on_when_messaging_is_on_and_the_key_is_absent_or_true(string? json) => Assert.True(Lane(json));

    [Theory]
    [InlineData("""{"laneDelivery":false}""")]
    [InlineData("""{"remote":"own-account","laneDelivery":false}""")]
    [InlineData("""{"remote":"off"}""")]
    [InlineData("""{"scope":"off","laneDelivery":true}""")]
    [InlineData("""{"remote":"off","laneDelivery":true}""")]
    public void Lane_delivery_is_off_when_the_person_set_it_false_or_messaging_is_off(string json) => Assert.False(Lane(json));

    [Fact]
    public void An_upgraded_profile_whose_config_never_named_the_key_has_lane_delivery_on_with_no_write()
    {
        var config = Path.Combine(root, HostSettings.FileName);
        Assert.True(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
        const string json = """{"version":1,"name":"kept","agentMessaging":{"allowAllTargets":false}}""";
        File.WriteAllText(config, json);
        Assert.True(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
        Assert.Equal(json, File.ReadAllText(config));
    }

    [Fact]
    public void A_section_with_a_problem_and_no_remote_or_scope_keeps_lane_delivery_off()
    {
        using var doc = JsonDocument.Parse("""{"allowAllTargetSessions":"s"}""");
        var (settings, problems) = AgentMessagingSettings.Read(doc.RootElement);
        Assert.NotEmpty(problems);
        Assert.False(settings.LaneDelivery);
    }

    [Theory]
    [InlineData("\"yes\"")]
    [InlineData("1")]
    [InlineData("null")]
    public void A_non_boolean_value_is_off_and_is_reported(string value)
    {
        using var doc = JsonDocument.Parse($$"""{"remote":"own-account","laneDelivery":{{value}}}""");
        var (settings, problems) = AgentMessagingSettings.Read(doc.RootElement);
        Assert.False(settings.LaneDelivery);
        Assert.Contains(problems, p => p.Contains("laneDelivery"));
    }

    [Fact]
    public void A_person_can_set_the_flag_with_config_and_a_kill_or_unreadable_file_leaves_it_off()
    {
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.remote", "own-account"], root, TextWriter.Null, TextWriter.Null));
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.laneDelivery", "true"], root, TextWriter.Null, TextWriter.Null));
        Assert.True(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
        new LiteKill(root).Kill();
        Assert.False(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
        File.WriteAllText(Path.Combine(root, HostSettings.FileName), "{ not json");
        Assert.False(HostSettings.CurrentAgentMessaging(root).LaneDelivery);
    }
}
