using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #4972 R4b: the assignment group rides a row only with the person's consent, a relay offering the group and the row's activation.
// No provider is observed anywhere yet, so the observation is unknown with a null value (fleet-registry-extension.md, quality).
public sealed class FleetAssignmentMetadataTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "abasm-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    static readonly FleetAssignment Work = new("slipgates", "danswett/agent-bridge", [4972], [9130]);
    bool consent = true;

    public void Dispose() { try { Directory.Delete(folder, true); } catch (DirectoryNotFoundException) { } }

    async Task<JsonElement> Row(Action<FleetAssignments, string> write, bool offered = true, LaunchOrigin? origin = null, LaunchLifecycle? claim = null)
    {
        Directory.CreateDirectory(folder);
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => new SessionProcess(10, time.GetUtcNow().AddMinutes(-1));
        source.TranscriptRead = _ => true;
        var store = new FleetAssignments(folder, time);
        var publisher = new FleetPublisher(source, "machine", time: time,
            activations: new FleetActivations(folder, time), errors: new DurableSessionErrors(folder, time),
            activated: (_, _, activation) => { write(store, activation); return true; },
            launchOrigin: (_, _) => origin, shareMetadata: () => consent, assignmentOf: store.Read,
            recordedLifecycle: (_, _) => claim, lifecyclePolicy: () => new FleetLifecyclePolicy("fleet-dec-0123456789ab", [], null));
        JsonElement? row = null;
        Assert.True(await publisher.PublishAsync((r, _) => { row = r.GetProperty("sessions")[0].Clone(); return Task.CompletedTask; },
            force: true, relaySupportsEvidence: true, relaySupportsLaneErrors: true, relaySupportsDurableErrors: true,
            relaySupportsMetadataLaunch: true, relaySupportsMetadataAssignment: offered, relaySupportsMetadataLifecycle: claim is not null));
        return row!.Value;
    }

    [Theory]
    [InlineData("launch", "launcher-claim")]
    [InlineData("person", "person-claim")]
    [InlineData("session", "session-claim")]
    public async Task A_held_assignment_is_an_unknown_observation_named_for_who_wrote_it(string by, string expected)
    {
        var row = await Row((store, activation) => _ = by switch
        {
            "launch" => store.Bind(activation, Work),
            "person" => store.Claim(activation, Work, FleetAssignments.Person),
            _ => store.Claim(activation, Work, activation),
        });
        var metadata = row.GetProperty("metadata");
        var o = metadata.GetProperty("o")[0];
        Assert.Equal((expected, "untrusted", "unknown", "2026-12-25T09:00:00Z"), (o[2].GetString(), o[3].GetString(), o[4].GetString(), o[1].GetString()));
        Assert.Equal(JsonValueKind.Null, metadata.GetProperty("assignment")[1].ValueKind);
        // Nothing observes a provider, so none is ever made up, nor any id the store holds.
        Assert.DoesNotContain("provider", metadata.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("9130", metadata.GetRawText(), StringComparison.Ordinal);
        RosterRoleMetadata.Read(metadata, named: false);
    }

    [Fact]
    public async Task A_released_or_absent_assignment_publishes_no_group()
    {
        Assert.False((await Row((store, activation) => store.Release(activation, FleetAssignments.Person))).TryGetProperty("metadata", out _));
        Assert.False((await Row((_, _) => { })).TryGetProperty("metadata", out _));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Without_consent_or_without_the_group_offered_no_assignment_is_published(bool consented, bool offered)
    {
        consent = consented;
        Assert.False((await Row((store, activation) => store.Bind(activation, Work), offered)).TryGetProperty("metadata", out _));
    }

    // Like the launch group, held whatever today's relay advertises until readers negotiate groups (#8996).
    [Fact]
    public void The_group_is_held_before_readers_negotiate_groups() =>
        Assert.False(FleetPublisher.AssignmentGroupOffered(new HashSet<string> { AgentBridge.Protocol.RegistryStreamProtocol.MetadataCapability }));

    [Fact]
    public async Task A_launched_row_carries_both_groups_each_with_its_own_observation()
    {
        var request = Guid.Parse("5e1f2a3b-4c5d-4e6f-8a7b-9c0d1e2f3a4b");
        var metadata = (await Row((store, activation) => store.Bind(activation, Work), origin: new LaunchOrigin(request, "agent"))).GetProperty("metadata");
        var o = metadata.GetProperty("o");
        Assert.Equal(("host-observed", "launcher-claim"), (o[metadata.GetProperty("launch")[0].GetInt32()][2].GetString(), o[metadata.GetProperty("assignment")[0].GetInt32()][2].GetString()));
        RosterRoleMetadata.Read(metadata, named: false);
    }

    // #8951 R4c: with a lifecycle claim too, each of the three groups points at its own observation, so the unknown assignment
    // never borrows the lifecycle claim's known quality.
    [Fact]
    public async Task A_launched_row_carries_all_three_groups_each_with_its_own_observation()
    {
        var metadata = (await Row((store, activation) => store.Bind(activation, Work), origin: new LaunchOrigin(Guid.NewGuid(), "agent"),
            claim: new LaunchLifecycle("builder-assignment", true))).GetProperty("metadata");
        var o = metadata.GetProperty("o");
        string Quality(string group) => o[metadata.GetProperty(group)[0].GetInt32()][4].GetString()!;
        Assert.Equal(3, o.GetArrayLength());
        Assert.Equal(("known", "unknown", "known"), (Quality("launch"), Quality("assignment"), Quality("lifecycle")));
        Assert.Equal(3, new[] { "launch", "assignment", "lifecycle" }.Select(g => metadata.GetProperty(g)[0].GetInt32()).Distinct().Count());
        RosterRoleMetadata.Read(metadata, named: false);
    }
}
