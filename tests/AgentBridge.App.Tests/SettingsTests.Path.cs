using Xunit;

public sealed partial class SettingsTests
{
    [Fact]
    public async Task The_apps_host_status_names_PATH_overflow_and_clears_the_warning_after_a_new_status()
    {
        await ConnectedWith(host.Status with { PathWarning = "PATH overflow: restart the host after removing stale tools entries." });
        Assert.Contains("PATH overflow", settings.HostState);
        await ConnectedWith(host.Status with { PathWarning = null });
        Assert.DoesNotContain("PATH overflow", settings.HostState);
    }

    [Fact]
    public async Task The_apps_host_status_shows_sender_outbox_custody_and_its_unreadable_debt()
    {
        await ConnectedWith(host.Status with { SenderCustody = "Sender outbox: 3 held (0.1 MB), 1 unreadable" });
        Assert.EndsWith(" - Sender outbox: 3 held (0.1 MB), 1 unreadable", settings.HostState);
        await ConnectedWith(host.Status with { SenderCustody = null });
        Assert.DoesNotContain("Sender outbox", settings.HostState);
    }

    [Fact]
    public async Task The_apps_host_status_shows_an_agents_config_problem()
    {
        const string said = "agents config has a problem: agents.restrictions; run agent-bridge-host config show";
        await ConnectedWith(host.Status with { AgentsConfig = said });
        Assert.EndsWith($" - {said}", settings.HostState);
        await ConnectedWith(host.Status with { AgentsConfig = null });
        Assert.DoesNotContain("agents config", settings.HostState);
    }
}
