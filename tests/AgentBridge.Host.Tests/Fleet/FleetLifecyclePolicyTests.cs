using System.Security.Cryptography;
using System.Text;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using Xunit;

// #8951 R4c-2: the person's host-local lifecycle policy. Anything not read cleanly publishes no lifecycle group (unknown).
public sealed class FleetLifecyclePolicyTests : IDisposable
{
    const string Session = "0f9e8d7c-6b5a-4c3d-9e2f-1a0b9c8d7e6f";
    readonly string folder = Directory.CreateTempSubdirectory("lifecycle-policy-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    string Write(string json)
    {
        File.WriteAllText(Path.Combine(folder, FleetLifecyclePolicy.FileName), json);
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..12];
    }

    [Fact]
    public void A_missing_file_is_no_policy() => Assert.Null(FleetLifecyclePolicy.Load(folder, []));

    [Fact]
    public void Each_class_takes_its_default_unless_the_person_sets_it_and_the_reference_names_the_exact_file()
    {
        var sha = Write("""{"id":"fleet-dec","classes":{"builder-assignment":{"protected":true,"keepAlive":true}}}""");
        var policy = FleetLifecyclePolicy.Load(folder, [])!;
        Assert.Equal(new RosterLifecycle("builder-assignment", $"fleet-dec-{sha}", true, true, true),
            policy.Apply(Session, new LaunchLifecycle("builder-assignment", true)));
        Assert.Equal(new RosterLifecycle("persistent", $"fleet-dec-{sha}", true, true, false), policy.Apply(Session, new LaunchLifecycle("persistent", false)));
        Assert.Equal(new RosterLifecycle("manual", $"fleet-dec-{sha}", true, false, false), policy.Apply(Session, new LaunchLifecycle("manual", false)));
        Assert.Equal(new RosterLifecycle("reviewer-once", $"fleet-dec-{sha}", false, false, true), policy.Apply(Session, new LaunchLifecycle("reviewer-once", true)));
    }

    [Fact]
    public void A_session_the_reaper_keeps_or_an_unreadable_keep_list_is_always_published_protected()
    {
        Write("""{"id":"fleet-dec"}""");
        Assert.True(FleetLifecyclePolicy.Load(folder, [Session.ToUpperInvariant()])!.Apply(Session, new("builder-assignment", false)).Protected);
        Assert.True(FleetLifecyclePolicy.Load(folder, null)!.Apply(Session, new("reviewer-once", false)).Protected);
        Assert.False(FleetLifecyclePolicy.Load(folder, [Guid.NewGuid().ToString()])!.Apply(Session, new("reviewer-once", false)).Protected);
    }

    [Theory]
    [InlineData("""{"id":"fleet-dec","classes":{"manual":{"protected":false,"keepAlive":false}}}""")]
    [InlineData("""{"id":"fleet dec"}""")]
    [InlineData("""{"id":"fleet-dec","extra":1}""")]
    [InlineData("""{"id":"fleet-dec","classes":{"unknown":{"protected":true,"keepAlive":true}}}""")]
    [InlineData("""{"id":"fleet-dec","classes":{"persistent":{"protected":true}}}""")]
    [InlineData("""{"id":"fleet-dec","id":"other"}""")]
    [InlineData("""not json""")]
    public void A_file_that_does_not_read_cleanly_is_no_policy(string json)
    {
        Write(json);
        Assert.Null(FleetLifecyclePolicy.Load(folder, []));
    }
}
