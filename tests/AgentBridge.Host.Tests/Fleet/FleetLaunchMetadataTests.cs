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
            shareMetadata: () => { consentReads++; return consent; });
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
    }

    // #9130 review: a signed row carrying the group needs `msig` too, or every reader refuses the publication (#8996 N1).
    [AgentBridge.Transport.Tests.WindowsFact("hostSign custody uses Windows DPAPI")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task The_host_signer_adds_the_metadata_signature_a_signed_launch_group_needs()
    {
        var profile = Directory.CreateTempSubdirectory("launch-msig-").FullName;
        try
        {
            byte[] point;
            using (var key = AgentBridge.Host.HostSignKey.LoadOrCreate(profile, AgentBridge.Transport.KeyStorage.Dpapi)) { point = key.PublicPoint; }
            consent = true;
            source.Sessions = [FleetPublisherTests.NewSession(1)];
            var launched = source.Sessions[0].Id;
            var publisher = new FleetPublisher(source, "machine", time: time, sign: r => FleetRecordSigning.SignExisting(r, profile),
                launchOrigin: (id, _) => id == launched ? new LaunchOrigin(Request, "agent") : null, shareMetadata: () => consent);
            Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsMetadataLaunch: true));
            Assert.True(Rows()[HaContract.NodeId(launched)].TryGetProperty("metadata", out _));
            Assert.True(FleetRecordSigning.VerifyMetadata(sent[^1], point));
            Assert.True(FleetRecordSigning.Verify(RosterMetadataSignature.Base(sent[^1]), point));
        }
        finally { Directory.Delete(profile, true); }
    }

    // A one-record publication that fits with `sig` alone but not with `msig` as well drops rows rather than failing.
    [Fact]
    public async Task The_record_budget_reserves_room_for_both_signatures_on_a_row_carrying_the_group()
    {
        consent = true;
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2)];
        var launched = source.Sessions[0].Id;
        FleetPublisher Make(string machine, Func<JsonElement, JsonElement>? sign) => new(source, machine, time: time, sign: sign,
            launchOrigin: (id, _) => id == launched ? new LaunchOrigin(Request, "agent") : null, shareMetadata: () => consent);
        var baseline = 0;
        Assert.True(await Make("m", null).PublishAsync((r, _) => { baseline = System.Text.Encoding.UTF8.GetByteCount(r.GetRawText()); return Task.CompletedTask; },
            force: true, relaySupportsMetadataLaunch: true));
        var cap = AgentBridge.Protocol.RegistryStreamProtocol.LegacyMaxRecordBytes;
        // Unsigned plus `sig` fits exactly; `msig` would pass the cap.
        var publisher = Make(new string('m', 1 + cap - 105 - baseline), r =>
        {
            var signed = System.Text.Json.Nodes.JsonNode.Parse(r.GetRawText())!.AsObject();
            signed["sig"] = new string('s', 96);
            if (RosterMetadataSignature.Carries(r)) { signed[RosterMetadataSignature.Member] = new string('s', 96); }
            return JsonSerializer.SerializeToElement(signed);
        });
        Assert.True(await publisher.PublishAsync((r, _) => { sent.Add(r.Clone()); return Task.CompletedTask; },
            force: true, relaySupportsMetadataLaunch: true, relayRecordMaxBytes: cap));
        Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(sent[^1].GetRawText()), 1, cap);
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
}
