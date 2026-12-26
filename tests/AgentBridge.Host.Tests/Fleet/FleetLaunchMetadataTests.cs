using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #4972 R4a: the launch group rides a row only with the person's consent and a relay offering the envelope and the group.
public sealed class FleetLaunchMetadataTests
{
    static readonly Guid Request = Guid.Parse("5e1f2a3b-4c5d-4e6f-8a7b-9c0d1e2f3a4b");
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 19, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];
    bool consent;
    int consentReads;
    FleetLifecyclePolicy? policy;

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    FleetPublisher Publisher()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2)];
        var launched = source.Sessions[0].Id;
        return new FleetPublisher(source, "machine", time: time,
            launchOrigin: (id, _) => id == launched ? new LaunchOrigin(Request, "agent") : null,
            shareMetadata: () => { consentReads++; return consent; },
            recordedLifecycle: (id, _) => id == launched ? new LaunchLifecycle("builder-assignment", true) : null, lifecyclePolicy: () => policy);
    }

    Dictionary<string, JsonElement> Rows() =>
        sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);

    [Fact]
    public async Task With_consent_and_the_group_offered_the_launched_row_carries_the_launch_group_alone()
    {
        consent = true;
        var publisher = Publisher();
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLaunch: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var rows = Rows();
        var metadata = rows[HaContract.NodeId(source.Sessions[0].Id)].GetProperty("metadata");
        Assert.Equal("""{"o":[[1,"2026-12-19T09:00:00Z","host-observed","untrusted","known"]],"launch":[0,{"requestId":"5e1f2a3b-4c5d-4e6f-8a7b-9c0d1e2f3a4b","launcherKind":"agent"}]}""",
            metadata.GetRawText());
        RosterRoleMetadata.Read(metadata, named: false);
        Assert.False(rows[HaContract.NodeId(source.Sessions[1].Id)].TryGetProperty("metadata", out _));
    }

    // #9130 review: an older reader refuses the whole publication on a group it does not know, and no relay yet omits one for it
    // (#8996), so a host keeps the group unpublished whatever today's relay advertises.
    [Fact]
    public void A_relay_offering_the_envelope_and_group_is_not_enough_before_readers_negotiate_groups()
    {
        IReadOnlySet<string> offered = new HashSet<string> { AgentBridge.Protocol.RegistryStreamProtocol.MetadataCapability, AgentBridge.Protocol.RegistryStreamProtocol.LaunchCapability };
        Assert.False(FleetPublisher.LaunchGroupOffered(offered));
        // #8951 R4c: today's relay advertises the lifecycle group too; it is held the same way.
        Assert.False(FleetPublisher.LifecycleGroupOffered(new HashSet<string>(offered) { AgentBridge.Protocol.RegistryStreamProtocol.LifecycleCapability }));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Without_consent_or_without_the_group_offered_no_row_carries_metadata(bool consented, bool offered)
    {
        consent = consented;
        var publisher = Publisher();
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLaunch: offered));
        Assert.All(Rows().Values, r => Assert.False(r.TryGetProperty("metadata", out _)));
    }

    [Fact]
    public async Task Turning_consent_off_withdraws_the_group_from_the_very_next_publish()
    {
        consent = true;
        var publisher = Publisher();
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLaunch: true));
        Assert.True(Rows()[HaContract.NodeId(source.Sessions[0].Id)].TryGetProperty("metadata", out _));
        var reads = consentReads;

        consent = false;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsMetadataLaunch: true));
        Assert.True(consentReads > reads);
        Assert.All(Rows().Values, r => Assert.False(r.TryGetProperty("metadata", out _)));
    }

    [Fact]
    public async Task A_heartbeat_restamps_the_observation_but_an_unchanged_launch_wakes_no_publish()
    {
        consent = true;
        var publisher = Publisher();
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLaunch: true));
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await publisher.PublishAsync(Put, relaySupportsMetadataLaunch: true));

        time.Advance(TimeSpan.FromSeconds(20));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsMetadataLaunch: true));
        Assert.Equal("2026-12-19T09:00:25Z", Rows()[HaContract.NodeId(source.Sessions[0].Id)].GetProperty("metadata").GetProperty("o")[0][1].GetString());
    }

    // #8951 R4c-2: the lifecycle group rides beside the launch group under the same consent, only with its own group offered and a
    // policy the person wrote; protection comes from that policy, the claim and the reaper's keep list, and endWhenIdle from the record.
    [Fact]
    public async Task With_a_policy_and_the_group_offered_the_launched_row_carries_its_lifecycle_beside_its_launch()
    {
        consent = true;
        var publisher = Publisher();
        policy = new FleetLifecyclePolicy("fleet-dec-0123456789ab", [source.Sessions[0].Id], null);
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLaunch: true, relaySupportsMetadataLifecycle: true));
        var metadata = Rows()[HaContract.NodeId(source.Sessions[0].Id)].GetProperty("metadata");
        Assert.Equal("""{"o":[[1,"2026-12-19T09:00:00Z","host-observed","untrusted","known"],[1,"2026-12-19T09:00:00Z","launcher-claim","untrusted","known"]],"launch":[0,{"requestId":"5e1f2a3b-4c5d-4e6f-8a7b-9c0d1e2f3a4b","launcherKind":"agent"}],"lifecycle":[1,{"class":"builder-assignment","policyRef":"fleet-dec-0123456789ab","protected":true,"keepAlive":false,"endWhenIdle":true}]}""",
            metadata.GetRawText());
        Assert.False(Rows()[HaContract.NodeId(source.Sessions[1].Id)].TryGetProperty("metadata", out _));

        policy = new FleetLifecyclePolicy("fleet-dec-0123456789ab", [], null);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsMetadataLifecycle: true));
        Assert.Equal("""{"o":[[1,"2026-12-19T09:00:01Z","launcher-claim","untrusted","known"]],"lifecycle":[0,{"class":"builder-assignment","policyRef":"fleet-dec-0123456789ab","protected":false,"keepAlive":false,"endWhenIdle":true}]}""",
            Rows()[HaContract.NodeId(source.Sessions[0].Id)].GetProperty("metadata").GetRawText());
    }

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public async Task Without_consent_the_group_offered_or_a_policy_no_lifecycle_is_published(bool consented, bool offered, bool written)
    {
        consent = consented;
        policy = written ? new FleetLifecyclePolicy("fleet-dec-0123456789ab", [], null) : null;
        var publisher = Publisher();
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLifecycle: offered));
        Assert.All(Rows().Values, r => Assert.False(r.TryGetProperty("metadata", out _)));
    }
}