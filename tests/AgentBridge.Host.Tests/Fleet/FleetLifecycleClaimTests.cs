using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// #8951: a fleet launch may claim a lifecycle class from the policy's closed set, for a new session only; a missing claim is manual.
public sealed class FleetLifecycleClaimTests
{
    [Theory]
    [InlineData("builder-assignment", null, true)]
    [InlineData("manual", null, true)]
    [InlineData(null, null, true)]
    [InlineData("ephemeral", null, false)]
    [InlineData("Persistent", null, false)]
    [InlineData("persistent", "a1b2c3", false)]
    public void A_launch_claims_only_a_policy_class_and_never_with_a_resume(string? lifecycle, string? resume, bool valid)
    {
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "next", resume is null ? "App" : "", "claude",
            Permissions: "ask", Resume: resume, Lifecycle: lifecycle);
        var json = JsonSerializer.SerializeToElement(input, ProtocolJson.Options);
        Assert.Equal(lifecycle is not null, json.TryGetProperty("lifecycle", out _));
        if (valid) { Assert.Equal(lifecycle, FleetGrantLaunch.Parse(json).Lifecycle); }
        else { Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(json)); }
    }
}
