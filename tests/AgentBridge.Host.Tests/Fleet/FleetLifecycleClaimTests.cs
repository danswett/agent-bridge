using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// #8951: a fleet launch may claim a lifecycle class for a new session only; a missing or unknown claim is recorded manual (#4972 ruling).
public sealed class FleetLifecycleClaimTests
{
    [Theory]
    [InlineData("builder-assignment", null, true)]
    [InlineData("manual", null, true)]
    [InlineData(null, null, true)]
    [InlineData("ephemeral", null, true)]
    [InlineData("Persistent", null, true)]
    [InlineData("persistent", "a1b2c3", false)]
    [InlineData("ephemeral", "a1b2c3", false)]
    public void A_launch_may_claim_any_class_but_never_with_a_resume(string? lifecycle, string? resume, bool valid)
    {
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "next", resume is null ? "App" : "", "claude",
            Permissions: "ask", Resume: resume, Lifecycle: lifecycle);
        var json = JsonSerializer.SerializeToElement(input, ProtocolJson.Options);
        Assert.Equal(lifecycle is not null, json.TryGetProperty("lifecycle", out _));
        if (valid) { Assert.Equal(lifecycle, FleetGrantLaunch.Parse(json).Lifecycle); }
        else { Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(json)); }
    }
}
