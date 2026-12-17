using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class SettingsTests
{
    async Task OfferMcpAsync(bool multiAgent = false)
    {
        host.Capabilities.Add(HostOps.AgentMcpSetupCapability);
        if (multiAgent) { host.Capabilities.Add(HostOps.AgentMcpMultiAgentSetupCapability); }
        await host.SendAsync(Events.HelloChanged, new { });
        await Wait.UntilAsync(() => connection.Can(HostOps.AgentMcpSetupCapability), "the MCP setup capability");
    }

    [Fact]
    public void MCP_repair_does_not_replace_hook_readiness_or_reopen_the_hooks_setup_step()
    {
        var agent = Agent("copilot", "Copilot CLI", ReadinessState.Unknown, setup: HookSetupState.Completed);
        var untested = new AgentReadinessRow(agent, mcpSetup: true);
        var ready = new AgentReadinessRow(agent with { LastHookHandledAt = DateTimeOffset.UtcNow }, mcpSetup: true);
        Assert.Equal("Not tested yet", untested.Status);
        Assert.Equal("Ready", ready.Status);
        var missing = new AgentReadinessRow(Agent("claude", "Claude Code", ReadinessState.NeedsAction, setup: HookSetupState.NotSetUp));
        Assert.DoesNotContain("MCP", SetupGuide.Steps(true, [ready, missing], false).Single(s => s.Id == "hooks").Detail);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Healthy_Copilot_rows_require_host_support_and_the_consent_shown_before_messaging_changed(bool supported, bool consent)
    {
        await Connected();
        if (supported) { await OfferMcpAsync(); }
        await ConnectedWith(FakeHost.StatusOf() with
        {
            Settings = new(true, AgentMessagingScope: consent ? "same-person" : "off"),
            Agents = new(DateTimeOffset.UtcNow, [Agent("copilot", "Copilot CLI", ReadinessState.Working, setup: HookSetupState.Completed)]),
        });
        host.Status = host.Status with { Settings = new(true, AgentMessagingScope: "same-person") };
        await connection.RefreshStatusAsync();
        await Wait.UntilAsync(() => settings.Agents.Count == 1, "the Copilot row");
        Assert.Equal(supported ? "Set up MCP" : null, settings.Agents.Single().SetUpVerb);
        host.On(HostOps.AgentsSetup, data =>
        {
            Assert.Equal(consent, data.GetProperty("registerMcp").GetBoolean());
            return new AgentSetupResult(true, "", true, new("fixture-config", "fixture-backup", true));
        });
        await settings.SetUpAgentAsync("copilot", mcpConsent: consent);
        Assert.Equal(supported ? 1 : 0, host.Sent(HostOps.AgentsSetup).Count);
        if (supported)
        {
            Assert.Contains("Migrated agent-bridge to slipgates", settings.Agents.Single().Status);
            Assert.Contains("fixture-backup", settings.Agents.Single().Status);
        }
        else { Assert.Contains("restart the host", settings.Error); }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Turning_messaging_on_requires_MCP_consent_and_displays_the_structured_notice(bool consent)
    {
        await Connected();
        await OfferMcpAsync();
        await ConnectedWith(FakeHost.StatusOf() with { Settings = new(true, AgentMessagingScope: "off") });
        var asked = 0;
        settings.ConfirmAgentMessagingOn = () => { asked++; return Task.FromResult(consent); };
        host.On(HostOps.Settings, data =>
        {
            Assert.True(data.GetProperty("registerMcp").GetBoolean());
            host.Status = host.Status with { Settings = new(true, AgentMessagingScope: "same-person"), McpRegistration = new("fixture-config", "fixture-backup", false) };
            return new SettingsResult(host.Status.Settings, false, McpRegistration: host.Status.McpRegistration);
        });
        settings.AgentMessagingSamePerson = true;
        await Wait.UntilAsync(() => asked == 1 && !settings.Busy, "the consent outcome");
        await connection.CallAsync(FakeHost.Barrier);
        Assert.Equal(consent ? 1 : 0, host.Sent(HostOps.Settings).Count);
        Assert.Equal(consent, settings.AgentMessagingSamePerson);
        Assert.Equal(consent, settings.AgentMessagingMcpNotice.Contains("fixture-backup", StringComparison.Ordinal));
        Assert.Contains("user-wide", AgentWords.McpConsent);
        Assert.Contains("across your workspaces", AgentWords.McpConsent);
    }
}
