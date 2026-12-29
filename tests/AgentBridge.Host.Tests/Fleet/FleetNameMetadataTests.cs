using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #4971 R3b-2: the host publishes the name group from its own store, naming who set the name and the store revision. Only a name
// whose source the host recorded is described; a legacy name, a title fallback or an unusable sidecar publishes no group.
public sealed class FleetNameMetadataTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "abnmd-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 28, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly string id;
    bool consent = true;

    public FleetNameMetadataTests()
    {
        Directory.CreateDirectory(folder);
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        id = source.Sessions[0].Id;
    }

    public void Dispose() { try { Directory.Delete(folder, true); } catch (DirectoryNotFoundException) { } }

    FleetNames Store(int bound = FleetNames.MaxSources) => new(folder, time, bound: bound);

    static void Rename(FleetNames names, FleetPublisherTests.Source source, string id, string name) =>
        names.Rename(source, JsonSerializer.SerializeToElement(new { id, name }));

    string Sidecar => Path.Combine(folder, FleetNames.SourcesFileName);

    async Task<JsonElement> Row(FleetNames names, bool offered = true)
    {
        var publisher = new FleetPublisher(source, "machine", names.Get, time, shareMetadata: () => consent, nameOf: names.Source);
        JsonElement? row = null;
        Assert.True(await publisher.PublishAsync((r, _) => { row = r.GetProperty("sessions")[0].Clone(); return Task.CompletedTask; },
            force: true, relaySupportsMetadataName: offered));
        return row!.Value;
    }

    [Fact]
    public void A_person_clear_survives_a_restart_and_a_launcher_name_cannot_resurrect_it()
    {
        var names = Store();
        Assert.True(names.TryNameNew(source, id, "first"));
        Rename(names, source, id, "");
        var restarted = Store();
        Assert.False(restarted.TryNameNew(source, id, "again"));
        Assert.Null(restarted.Get(id));
        Assert.Equal(("", "person"), restarted.Source(id) is { } s ? (s.Name, s.By) : default);
    }

    [Fact]
    public void A_person_rename_outranks_the_launcher_name_with_a_later_revision()
    {
        var names = Store();
        Assert.True(names.TryNameNew(source, id, "launched"));
        var launched = names.Source(id)!;
        Assert.Equal(("launched", "launcher"), (launched.Name, launched.By));
        Rename(names, source, id, "renamed");
        var renamed = Store().Source(id)!;
        Assert.Equal(("renamed", "person"), (renamed.Name, renamed.By));
        Assert.True(renamed.Revision > launched.Revision);
        Assert.False(Store().TryNameNew(source, id, "launched"));
    }

    [Fact]
    public void A_legacy_name_or_one_the_sidecar_disagrees_with_has_no_source()
    {
        File.WriteAllText(Path.Combine(folder, FleetNames.FileName), $"{{\"{id}\":\"legacy\"}}");
        Assert.Equal("legacy", Store().Get(id));
        Assert.Null(Store().Source(id));
        // An older host renamed it after a rollback: the names file moved, the sidecar did not.
        Rename(Store(), source, id, "sourced");
        File.WriteAllText(Path.Combine(folder, FleetNames.FileName), $"{{\"{id}\":\"rolled\"}}");
        Assert.Null(Store().Source(id));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{\"schema\":\"agent-bridge.fleet-name-sources/v1\",\"dropped\":0,\"entries\":{\"x\":{\"name\":\"a\",\"by\":\"robot\",\"revision\":1,\"writtenAt\":\"2026-12-28T09:00:00.0000000+00:00\"}}}")]
    [InlineData("{\"schema\":\"agent-bridge.fleet-name-sources/v1\",\"dropped\":0,\"entries\":{\"x\":{\"name\":\"\",\"by\":\"launcher\",\"revision\":1,\"writtenAt\":\"2026-12-28T09:00:00.0000000+00:00\"}}}")]
    public void An_unusable_sidecar_means_no_sources_is_never_overwritten_and_refuses_launcher_names(string text)
    {
        File.WriteAllText(Sidecar, text);
        var names = Store();
        Assert.False(names.SourcesUsable);
        Assert.False(names.TryNameNew(source, id, "launched"));
        Rename(names, source, id, "person");
        Assert.Equal("person", names.Get(id));
        Assert.Null(names.Source(id));
        Assert.Equal(text, File.ReadAllText(Sidecar));
    }

    [Fact]
    public void The_sidecar_keeps_at_most_its_bound_dropping_the_oldest_written()
    {
        source.Sessions = [.. Enumerable.Range(1, 3).Select(FleetPublisherTests.NewSession)];
        var names = Store(bound: 2);
        foreach (var (s, i) in source.Sessions.Select((s, i) => (s, i)))
        {
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.True(names.TryNameNew(source, s.Id, "n" + i));
        }
        var restarted = Store(bound: 2);
        Assert.Null(restarted.Source(source.Sessions[0].Id));
        Assert.NotNull(restarted.Source(source.Sessions[2].Id));
        Assert.Equal(1, restarted.Dropped);
    }

    [Theory]
    [InlineData(true, "person-claim", "person")]
    [InlineData(false, "launcher-claim", "launcher")]
    public async Task A_sourced_name_rides_the_row_as_a_known_claim_at_its_revision(bool person, string claim, string by)
    {
        var names = Store();
        if (person) { Rename(names, source, id, "named"); } else { Assert.True(names.TryNameNew(source, id, "named")); }
        var row = await Row(names);
        Assert.Equal("named", row.GetProperty("name").GetString());
        var metadata = row.GetProperty("metadata");
        var o = metadata.GetProperty("o")[metadata.GetProperty("name")[0].GetInt32()];
        Assert.Equal((names.Source(id)!.Revision, claim, "known"), (o[0].GetInt64(), o[2].GetString(), o[4].GetString()));
        Assert.Equal(by, metadata.GetProperty("name")[1].GetProperty("source").GetString());
        RosterRoleMetadata.Read(metadata, named: true);
    }

    [Fact]
    public async Task A_person_clear_rides_a_nameless_row_as_a_cleared_person_claim()
    {
        var names = Store();
        Rename(names, source, id, "named");
        Rename(names, source, id, "");
        var row = await Row(names);
        Assert.False(row.TryGetProperty("name", out _));
        var group = row.GetProperty("metadata").GetProperty("name")[1];
        Assert.Equal(("person", true), (group.GetProperty("source").GetString(), group.GetProperty("cleared").GetBoolean()));
        RosterRoleMetadata.Read(row.GetProperty("metadata"), named: false);
    }

    [Fact]
    public async Task A_legacy_or_title_name_publishes_no_group()
    {
        File.WriteAllText(Path.Combine(folder, FleetNames.FileName), $"{{\"{id}\":\"legacy\"}}");
        Assert.False((await Row(Store())).TryGetProperty("metadata", out _));
        File.Delete(Path.Combine(folder, FleetNames.FileName));
        source.Sessions = [FleetPublisherTests.NewSession(1) with { NamedTitle = "titled" }];
        Assert.False((await Row(Store())).TryGetProperty("metadata", out _));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Without_consent_or_without_the_group_offered_no_name_group_is_published(bool consented, bool offered)
    {
        consent = consented;
        var names = Store();
        Rename(names, source, id, "named");
        Assert.False((await Row(names, offered)).TryGetProperty("metadata", out _));
    }

    [Fact]
    public void The_group_is_held_before_readers_negotiate_groups() =>
        Assert.False(FleetPublisher.NameGroupOffered(new HashSet<string> { AgentBridge.Protocol.RegistryStreamProtocol.MetadataCapability }));

    // A resumed session keeps its id, so its label and the label's source come back together (R3a, #4971).
    [Fact]
    public async Task A_resumed_session_keeps_its_label_and_group()
    {
        Rename(Store(), source, id, "kept");
        var row = await Row(Store());
        Assert.Equal("kept", row.GetProperty("name").GetString());
        Assert.Equal("person", row.GetProperty("metadata").GetProperty("name")[1].GetProperty("source").GetString());
    }
}
