using System.Runtime.Versioning;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

[CollectionDefinition("Launch HA environment", DisableParallelization = true)]
public sealed class LaunchHaEnvironmentCollection;

// HA retirement H3 (#7686): a launch no longer overlays AGENT_HA_URL or refuses for a missing
// Home Assistant address. The child keeps whatever it inherits, like every other variable.
[Collection("Launch HA environment")]
[Trait("Category", "Network")]
[SupportedOSPlatform("windows")]
public sealed class LaunchHaEnvironmentFlowTests : LaunchFlowFixture
{
    const string UrlVariable = "AGENT_HA_URL";

    [Theory]
    [InlineData(null)]
    [InlineData("https://unrelated.example/api")]
    public async Task A_launch_sets_no_HA_address_and_never_refuses_for_one(string? inherited)
    {
        var before = Environment.GetEnvironmentVariable(UrlVariable, EnvironmentVariableTarget.Process);
        try
        {
            Environment.SetEnvironmentVariable(UrlVariable, inherited, EnvironmentVariableTarget.Process);
            var launcher = new LaunchService(source, probe, screens, starter, locator, new AgencyCatalog(agency),
                new LaunchServiceOptions
                {
                    CopilotHome = f.CopilotHome, ClaudeHome = f.ClaudeHome, CodexHome = f.CodexHome,
                    Config = Config(), PlatformSupported = true,
                    PollInterval = TimeSpan.FromMilliseconds(25), IsSystemDirectory = _ => false,
                }, log: logged.Enqueue);

            var result = await launcher.LaunchAsync(
                new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

            Assert.Equal(LaunchOutcome.Started, result.Outcome);
            var spec = Assert.Single(starter.Specs);
            Assert.DoesNotContain(UrlVariable, spec.Environment!.Keys);
            var child = WindowsAgentStarter.EnvironmentBlock(spec.Environment!).Split('\0')
                .SingleOrDefault(e => e.StartsWith(UrlVariable + "=", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(inherited is null ? null : UrlVariable + "=" + inherited, child);
            Assert.DoesNotContain(logged, line => line.Contains("reply path", StringComparison.OrdinalIgnoreCase));
        }
        finally { Environment.SetEnvironmentVariable(UrlVariable, before, EnvironmentVariableTarget.Process); }
    }
}