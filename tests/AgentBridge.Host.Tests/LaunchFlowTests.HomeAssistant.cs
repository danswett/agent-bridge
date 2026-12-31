using System.Runtime.Versioning;
using System.Text.Json;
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

    // Kept from before H3 as a native launch case (#10132 review): a credential failure still starts the
    // launch, a starter failure fails it, and neither leaks the exception's message.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Credential_and_starter_failures_never_report_the_token(bool credentialFailure)
    {
        const string token = "synthetic-agent-principal";
        var error = new IOException($"Could not use {token}");
        if (!credentialFailure) { starter.Throws = error; }
        var launcher = Launcher(credentialFailure ? error : null);

        var result = await launcher.LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "phone");

        Assert.Equal(credentialFailure ? LaunchOutcome.Started : LaunchOutcome.Failed, result.Outcome);
        Assert.Contains(logged, line => line.Contains(credentialFailure ? "no agent credential was issued" : "could not be started", StringComparison.Ordinal));
        var reported = string.Join('\n', logged) + JsonSerializer.Serialize(result, ProtocolJson.Options);
        Assert.DoesNotContain(token, reported);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://unrelated.example/api")]
    public async Task A_launch_sets_no_HA_address_and_never_refuses_for_one(string? inherited)
    {
        var before = Environment.GetEnvironmentVariable(UrlVariable, EnvironmentVariableTarget.Process);
        try
        {
            Environment.SetEnvironmentVariable(UrlVariable, inherited, EnvironmentVariableTarget.Process);
            var result = await Launcher().LaunchAsync(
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

    LaunchService Launcher(Exception? credentialError = null)
    {
        var options = new LaunchServiceOptions
        {
            CopilotHome = f.CopilotHome,
            ClaudeHome = f.ClaudeHome,
            CodexHome = f.CodexHome,
            Config = Config(),
            PlatformSupported = true,
            PollInterval = TimeSpan.FromMilliseconds(25),
            IsSystemDirectory = _ => false,
        };
        return new LaunchService(source, probe, screens, starter, locator, new AgencyCatalog(agency), options,
            log: logged.Enqueue, credentials: new HaTestCredentials(credentialError), account: new HaTestAccount());
    }

    sealed class HaTestCredentials(Exception? error = null) : ILaunchCredentials
    {
        public string? Prepare(string session, string launchId, int depth) => error is null ? "synthetic-agent-principal" : throw error;
        public void Bind(string launchId, int processId, DateTimeOffset startedAt) { }
        public void Abandon(string launchId) { }
    }

    sealed class HaTestAccount : ILaunchAccount
    {
        public Task<LaunchAccount> CheckAsync(string? expectedLogin, CancellationToken cancellationToken) =>
            Task.FromResult(LaunchAccount.Allowed("synthetic-launch-account"));
    }
}