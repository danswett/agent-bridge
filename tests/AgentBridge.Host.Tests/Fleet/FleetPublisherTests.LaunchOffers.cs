using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetPublisherTests
{
    static FleetLaunchOffer LaunchOffer() => new(1, true, [new("copilot", ["gpt-6.1-sol"], ["high"], [])], [new("repo")]);

    [Theory]
    [InlineData("repo\U000E0001", false)]
    [InlineData("repo\U0001BCA0", false)]
    [InlineData("repo\U0001F680", true)]
    public void Workspace_labels_classify_supplementary_scalars_without_rejecting_visible_characters(string label, bool valid)
    {
        var offer = LaunchOffer() with { Workspaces = [new(label)] };
        Assert.Equal(valid, FleetLaunchOffers.IsLabel(label));
        Assert.Equal(valid, FleetLaunchOffers.Valid(JsonSerializer.SerializeToElement(offer, ProtocolJson.Options)));
    }

    [Fact]
    public async Task Launch_offers_are_capability_gated_sharing_gated_and_ride_the_existing_record()
    {
        var calls = 0;
        var publisher = new FleetPublisher(source, "machine", time: time, launchOffers: () => { calls++; return LaunchOffer(); });
        Assert.True(await publisher.PublishAsync(Put));
        Assert.False(sent[^1].TryGetProperty("launch", out _));
        Assert.True(await publisher.PublishAsync(Put, force: true, share: false, relaySupportsLaunchOffers: true));
        Assert.False(sent[^1].TryGetProperty("launch", out _));
        Assert.Equal(0, calls);
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsLaunchOffers: true));
        Assert.Equal(1, calls);
        var record = sent[^1];
        Assert.Null(new SessionRegistry(time).Put("account", "machine", record));
        var parsed = Assert.Single(RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record })]));
        Assert.Equal(record.GetProperty("launch").GetRawText(), parsed.Launch?.GetRawText());
        Assert.Null((parsed with { Online = false }).Launch);
        Assert.Null((parsed with { HasRegistryRecord = false }).Launch);
        Assert.DoesNotContain("private", record.GetProperty("launch").GetRawText());
    }

    [Theory]
    [InlineData("prompt", -1)]
    [InlineData("profiles", 0)]
    [InlineData("path", 1)]
    [InlineData("unknown", 0)]
    public void The_relay_refuses_private_or_unknown_offer_fields_at_every_level(string field, int level)
    {
        var offer = JsonSerializer.SerializeToNode(LaunchOffer(), ProtocolJson.Options)!;
        var where = level switch { 0 => offer["agents"]![0]!, 1 => offer["workspaces"]![0]!, _ => offer };
        where[field] = "private";
        var record = JsonSerializer.SerializeToElement(new
        { v = 1, machine = "machine", epoch = "aaaaaaaaaaaaaaaa", seq = 1, at = time.GetUtcNow(), truncated = false, sessions = new object[0], launch = offer });
        Assert.Equal("bad-record", new SessionRegistry(time).Put("account", "machine", record));
    }

    [Theory]
    [InlineData("\"v\":1,\"v\":1")]
    [InlineData("\"v\":2")]
    public void Duplicate_or_unknown_offer_versions_are_never_accepted(string version)
    {
        var json = JsonSerializer.Serialize(LaunchOffer(), ProtocolJson.Options).Replace("\"v\":1", version, StringComparison.Ordinal);
        Assert.False(FleetLaunchOffers.Valid(JsonDocument.Parse(json).RootElement));
    }

    // R1b: seatRoles is optional and only ever true; the old shape still validates, so either side may be older.
    [Theory]
    [InlineData(null, true, false)]
    [InlineData(",\"seatRoles\":true", true, true)]
    [InlineData(",\"seatRoles\":false", false, false)]
    [InlineData(",\"seatRoles\":\"true\"", false, false)]
    [InlineData(",\"seatRoles\":true,\"seatRoles\":true", false, false)]
    public void Seat_roles_is_an_optional_true_only_member_beside_the_unchanged_old_shape(string? member, bool valid, bool seats)
    {
        var json = JsonSerializer.Serialize(LaunchOffer(), ProtocolJson.Options);
        Assert.DoesNotContain("seatRoles", json);
        var offer = JsonDocument.Parse(member is null ? json : json[..^1] + member + "}").RootElement;
        Assert.Equal((valid, seats), (FleetLaunchOffers.Valid(offer), FleetLaunchOffers.SeatRoles(offer)));
    }

    [Fact]
    public async Task Seat_roles_is_published_only_on_the_relay_capability_and_a_new_relay_accepts_the_record()
    {
        var publisher = new FleetPublisher(source, "machine", time: time, launchOffers: LaunchOffer);
        await publisher.PublishAsync(Put, relaySupportsLaunchOffers: true);
        Assert.False(sent[^1].GetProperty("launch").TryGetProperty("seatRoles", out _));
        await publisher.PublishAsync(Put, force: true, relaySupportsLaunchOffers: true, relaySupportsLaunchSeatRoles: true);
        var record = sent[^1];
        Assert.True(record.GetProperty("launch").GetProperty("seatRoles").GetBoolean());
        Assert.Null(new SessionRegistry(time).Put("account", "machine", record));
        var parsed = Assert.Single(RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record })]));
        Assert.True(FleetLaunchOffers.SeatRoles(parsed.Launch!.Value));
    }

    [Fact]
    public void Production_keeps_seat_roles_dark_until_the_reader_floor()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var publication = program[program.IndexOf("fleetPublication.RunAsync(", StringComparison.Ordinal)..];
        Assert.Contains("relaySupportsLaunchSeatRoles: false,", publication[..publication.IndexOf(")));", StringComparison.Ordinal)]);
    }

    [Fact]
    public async Task The_same_launch_record_survives_local_registry_bootstrap_and_deltas_and_disappears_offline()
    {
        var publisher = new FleetPublisher(source, "machine", time: time, launchOffers: LaunchOffer);
        await publisher.PublishAsync(Put, relaySupportsLaunchOffers: true);
        var cache = new RelayRegistryCache();
        const string Generation = "aaaaaaaaaaaaaaaa";
        var record = sent[^1];
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, part = 1, of = 1, machine = "machine", online = true, record }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, known = new object[0] })]));
        Assert.True(Assert.Single(RelayFleetRoster.Parse(cache.Snapshot!.Frames)).Launch!.Value.GetProperty("launchRequest").GetBoolean());
        var changed = JsonSerializer.SerializeToNode(record)!;
        changed["launch"]!["launchRequest"] = false;
        cache.ApplyChanged(JsonSerializer.SerializeToElement(new { t = "registry-changed", generation = Generation, revision = 1, machine = "machine", online = true, record = changed }));
        Assert.False(Assert.Single(RelayFleetRoster.Parse(cache.Snapshot!.Frames)).Launch!.Value.GetProperty("launchRequest").GetBoolean());
        cache.ApplyChanged(JsonSerializer.SerializeToElement(new { t = "registry-changed", generation = Generation, revision = 2, machine = "machine", online = false, record = (object?)null }));
        Assert.Null(Assert.Single(RelayFleetRoster.Parse(cache.Snapshot!.Frames)).Launch);
        Assert.False(FleetLaunchOffers.Valid(JsonDocument.Parse("""{"v":1,"launchRequest":true,"agents":[],"workspaces":[{"label":"\uD800","isolate":true}]}""").RootElement));
    }

    [Fact]
    public async Task Invalid_or_overfull_offers_are_diagnosed_without_evicting_session_routing()
    {
        var logs = new List<string>();
        var invalid = LaunchOffer() with { Workspaces = [new(@"C:\private")] };
        var publisher = new FleetPublisher(source, "machine", time: time, launchOffers: () => invalid, log: logs.Add);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsLaunchOffers: true));
        Assert.False(sent[^1].TryGetProperty("launch", out _));
        Assert.Contains("fleet launch offers: invalid-or-too-large", logs);
        Assert.Equal(source.Sessions.Count, sent[^1].GetProperty("sessions").GetArrayLength());
        await publisher.PublishAsync(Put, force: true, relaySupportsLaunchOffers: true);
        Assert.Single(logs);
        source.Sessions = Enumerable.Range(1, 64).Select(NewSession).ToList();
        var crowded = new FleetPublisher(source, "machine", _ => new string('+', 64), time, launchOffers: LaunchOffer, log: logs.Add);
        Assert.True(await crowded.PublishAsync(Put, relaySupportsEvidence: true, relaySupportsLaunchOffers: true));
        Assert.False(sent[^1].TryGetProperty("launch", out _));
        Assert.Contains("fleet launch offers: record-limit", logs);
        Assert.Null(new SessionRegistry(time).Put("account", "machine", sent[^1]));
        var baseline = new FleetPublisher(source, "machine", _ => new string('+', 64), time);
        await baseline.PublishAsync(Put, relaySupportsEvidence: true);
        Assert.Equal(sent[^1].GetProperty("sessions").GetArrayLength(), sent[^2].GetProperty("sessions").GetArrayLength());
        var huge = LaunchOffer() with { Agents = [new("copilot", Enumerable.Range(0, 40).Select(i => "model" + i + new string('x', 110)).ToArray(), [], [])] };
        Assert.False(FleetLaunchOffers.Valid(JsonSerializer.SerializeToElement(huge, ProtocolJson.Options)));
    }
}
