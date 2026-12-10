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
}
