using System.Text.Json;
using AgentBridge.Host;
using Xunit;

public sealed class FleetRoleLaunchPolicyTests
{
    static (AgentPolicy Policy, IReadOnlyList<string> Problems) Read(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return AgentPolicy.Read(doc.RootElement);
    }

    [Fact]
    public void Local_role_policy_is_off_until_explicitly_configured()
    {
        var absent = Read("{}");
        Assert.False(absent.Policy.FleetRoleLaunch.Enabled);
        Assert.Empty(absent.Policy.FleetRoleLaunch.LeadRoles);
        Assert.Empty(absent.Problems);
        var configured = Read("""{"fleetRoleLaunch":{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief","Engineering"]}}""");
        Assert.True(configured.Policy.FleetRoleLaunch.Enabled);
        Assert.Equal(6, configured.Policy.FleetRoleLaunch.LivePerMachine);
        Assert.Equal(3, configured.Policy.FleetRoleLaunch.LaunchesPerCallerPerHour);
        Assert.Equal(["Chief", "Engineering"], configured.Policy.FleetRoleLaunch.LeadRoles);
        Assert.Empty(configured.Problems);
    }

    [Theory]
    [InlineData("false")]
    [InlineData("{}")]
    [InlineData("""{"enabled":true,"livePerMachine":0,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":61,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":0,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":61,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":1.5,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":"3","leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":null,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":[]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief","Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["SG Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":[null]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief"],"grant":"ignored"}""")]
    [InlineData("""{"enabled":true,"enabled":false,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":2147483648,"launchesPerCallerPerHour":3,"leadRoles":["Chief"]}""")]
    [InlineData("""{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":true,"leadRoles":["Chief"]}""")]
    public void Invalid_or_incomplete_permission_is_reported_and_never_enabled(string value)
    {
        var result = Read("{\"fleetRoleLaunch\":" + value + "}");
        Assert.Equal(FleetRoleLaunchPolicy.Off, result.Policy.FleetRoleLaunch);
        Assert.Single(result.Problems);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(60)]
    public void Bounds_and_explicit_disable_are_preserved(int cap)
    {
        var result = Read($$$"""{"fleetRoleLaunch":{"enabled":false,"livePerMachine":{{{cap}}},"launchesPerCallerPerHour":{{{cap}}},"leadRoles":["Chief"]}}""");
        Assert.False(result.Policy.FleetRoleLaunch.Enabled);
        Assert.Equal(cap, result.Policy.FleetRoleLaunch.LivePerMachine);
        Assert.Equal(cap, result.Policy.FleetRoleLaunch.LaunchesPerCallerPerHour);
        Assert.Empty(result.Problems);
    }

    [Fact]
    public void Role_count_is_bounded_and_invalid_changes_never_replace_the_saved_setting()
    {
        var folder = Directory.CreateTempSubdirectory("ab-role-policy-").FullName;
        try
        {
            string Policy(int roles) => JsonSerializer.Serialize(new { enabled = true, livePerMachine = 6,
                launchesPerCallerPerHour = 3, leadRoles = Enumerable.Range(0, roles).Select(i => $"lead-{i}").ToArray() });
            using var output = new StringWriter();
            using var error = new StringWriter();
            int Set(string key, string value) => ConfigCommands.Run(["config", "set", key, value], folder, output, error);
            Assert.Equal(0, Set("agents.fleetRoleLaunch", Policy(16)));
            var path = Path.Combine(folder, HostSettings.FileName);
            var before = File.ReadAllText(path);
            Assert.Equal(16, HostSettings.Load(folder).Settings.Agents.FleetRoleLaunch.LeadRoles.Count);
            Assert.Equal(1, Set("agents.fleetRoleLaunch", Policy(17)));
            Assert.Contains("Not written", error.ToString());
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(2, Set("agents.fleetRoleLaunch.livePerMachine", "60"));
            Assert.Equal(before, File.ReadAllText(path));
            Assert.Equal(0, ConfigCommands.Run(["config", "unset", "agents.fleetRoleLaunch"], folder, output, error));
            Assert.False(HostSettings.Load(folder).Settings.Agents.FleetRoleLaunch.Enabled);
        }
        finally { Directory.Delete(folder, true); }
    }
}
