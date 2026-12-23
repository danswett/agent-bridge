using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

// R2 (#4969) slice 10: metadata rides the signed record, so each change replaces a machine's groups whole and nothing
// merges back from an earlier revision. The cache tests feed frames directly; the last one puts through public ingress (R2h).
public sealed class RegistryMetadataStreamTests
{
    const string Generation = "0123456789abcdef";

    public static JsonObject Full(long seq, int pages = 1, int page = 0)
    {
        var record = JsonNode.Parse(RegistryMachineMetadataTests.Record(RegistryMachineMetadataTests.Machine).GetRawText())!.AsObject();
        record["seq"] = seq;
        var groups = new[] { RegistryRoleMetadataTests.Shared, RegistryRoleMetadataTests.Provenance, RegistryRoleMetadataTests.Meter };
        // The shared group carries name metadata, which needs a named session.
        record["sessions"] = new JsonArray(groups.Select((metadata, i) =>
        {
            var session = JsonNode.Parse(RegistryRoleMetadataTests.Record(metadata, i == 0 ? "builder-7" : null).GetProperty("sessions")[0].GetRawText())!;
            session["id"] = $"{i}123456789abcdef";
            session["node"] = $"agent_bridge_{i}123456789abcdef";
            return session;
        }).Where((_, i) => pages == 1 || i % pages == page).ToArray());
        if (pages > 1) { record["page"] = page; record["pages"] = pages; record["sig"] = "s"; }
        return record;
    }

    public static JsonObject Bare(long seq)
    {
        var record = Full(seq);
        record.Remove("machineMetadata");
        foreach (var session in record["sessions"]!.AsArray()) { session!.AsObject().Remove("metadata"); }
        return record;
    }

    static JsonElement Frame(string type, long revision, JsonObject fields, string generation = Generation)
    {
        fields["t"] = type;
        fields["generation"] = generation;
        fields["revision"] = revision;
        return JsonSerializer.SerializeToElement(fields);
    }

    static JsonElement[] Baseline(JsonObject record, long revision = 1) =>
    [
        Frame("registry", revision, new() { ["machine"] = "M", ["part"] = 1, ["of"] = 1, ["online"] = true, ["record"] = record }),
        Frame("registry", revision, new() { ["known"] = new JsonArray() }),
    ];

    static JsonElement Change(long revision, JsonObject? record, string generation = Generation) => Frame("registry-changed", revision,
        record is null ? new() { ["machine"] = "M", ["online"] = false, ["record"] = null } : new() { ["machine"] = "M", ["online"] = true, ["record"] = record },
        generation);

    static JsonElement Removed(long revision) => Frame("registry-changed", revision, new() { ["machine"] = "M", ["removed"] = true });

    static JsonNode? Row(RelayRegistryCache cache) =>
        cache.Snapshot!.Frames.Where(f => f.GetProperty("machine").GetString() == "M").Select(f => JsonNode.Parse(f.GetProperty("record").GetRawText()))
            .DefaultIfEmpty(JsonValue.Create("absent")).Single();

    static void Same(JsonNode expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"expected {expected.ToJsonString()}\nactual {actual?.ToJsonString()}");

    static RelayRegistryCache Current(JsonObject record)
    {
        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), Baseline(record)));
        return cache;
    }

    [Fact]
    public void Every_group_survives_baseline_and_change_and_each_change_replaces_them_whole()
    {
        var cache = Current(Full(1));
        Same(Full(1), Row(cache));
        cache.ApplyChanged(Change(2, Bare(2)));
        Same(Bare(2), Row(cache));
        cache.ApplyChanged(Change(3, Full(3)));
        Same(Full(3), Row(cache));
        cache.ApplyChanged(Change(4, null));
        Assert.Null(Row(cache));
        cache.ApplyChanged(Change(5, Bare(5)));
        Same(Bare(5), Row(cache));
        cache.ApplyChanged(Change(6, Full(6)));
        cache.ApplyChanged(Removed(7));
        Same(JsonValue.Create("absent")!, Row(cache));
        cache.ApplyChanged(Change(8, Bare(8)));
        Same(Bare(8), Row(cache));
    }

    [Fact]
    public void Buffered_changes_replay_in_order_and_covered_revisions_cannot_restore_groups()
    {
        var cache = new RelayRegistryCache();
        var lease = cache.BeginBaseline();
        cache.ApplyChanged(Change(1, Full(9)));
        cache.ApplyChanged(Change(2, Bare(2)));
        Assert.Null(cache.Snapshot);
        Assert.True(cache.CompleteBaseline(lease, Baseline(Full(1))));
        Same(Bare(2), Row(cache));
        cache.ApplyChanged(Change(2, Full(10)));
        cache.ApplyChanged(Change(1, Full(11)));
        Same(Bare(2), Row(cache));
        Assert.Equal(2, cache.Snapshot!.Revision);
    }

    [Theory, InlineData("gap"), InlineData("generation"), InlineData("disconnect"), InlineData("malformed")]
    public void Lost_continuity_drops_every_group_until_a_fresh_baseline_which_alone_decides_them(string fault)
    {
        var cache = Current(Full(1));
        var signals = 0;
        cache.ResyncNeeded += () => signals++;
        if (fault == "gap") { cache.ApplyChanged(Change(3, Full(3))); }
        else if (fault == "generation") { cache.ApplyChanged(Change(2, Full(2), "fedcba9876543210")); }
        else if (fault == "disconnect") { cache.Invalidate(); }
        else { cache.ApplyChanged(Frame("registry-changed", 2, new() { ["machine"] = "M", ["online"] = true, ["record"] = Full(2), ["stale"] = "yes" })); }
        Assert.Null(cache.Snapshot);
        Assert.Equal(fault == "disconnect" ? 0 : 1, signals);
        cache.ApplyChanged(Change(2, Full(2)));
        Assert.Null(cache.Snapshot);
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), Baseline(Bare(4), 4)));
        Same(Bare(4), Row(cache));
    }

    [Fact]
    public void A_page_set_keeps_machine_metadata_from_its_signed_head_and_session_groups_in_page_order()
    {
        var cache = Current(Bare(1));
        cache.ApplyChanged(Change(2, Full(2, pages: 2, page: 0)));
        Same(Bare(1), Row(cache));
        cache.ApplyChanged(Change(3, Full(2, pages: 2, page: 1)));
        var record = Row(cache)!.AsObject();
        Same(Full(2, 2, 0), record["head"]);
        Same(Full(2)["machineMetadata"]!, record["machineMetadata"]);
        var whole = Full(2)["sessions"]!.AsArray();
        Same(new JsonArray(whole[0]!.DeepClone(), whole[2]!.DeepClone(), whole[1]!.DeepClone()), record["sessions"]);
        cache.ApplyChanged(Change(4, Bare(4)));
        Same(Bare(4), Row(cache));
    }

    // R2h (#4969): the relay advertises every group and the machine envelope, and serves a full record as put, then its bare
    // replacement whole. No producer publishes these yet (#8996).
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_relay_advertises_every_metadata_group_and_admits_and_replaces_a_full_record()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        Assert.All(new[] { RegistryStreamProtocol.MetadataCapability, RegistryStreamProtocol.DisplayRoleCapability, RegistryStreamProtocol.NameCapability,
            RegistryStreamProtocol.LifecycleCapability, RegistryStreamProtocol.LaunchCapability, RegistryStreamProtocol.AssignmentCapability,
            RegistryStreamProtocol.QueueCapability, RegistryStreamProtocol.UsageCapability, RegistryStreamProtocol.MachineCapability },
            c => Assert.Contains(c, host.Relay.Capabilities));
        // A reader advertising every group takes the record whole (#8996); one that does not gets its base.
        await using var watcher = await relay.ConnectAsync(token, "watcher", "app", registryMetadata: [.. RosterMetadataSignature.Groups]);
        watcher.Relay.StartRegistryStream();
        await Wait.UntilAsync(() => watcher.Relay.RegistrySnapshot is not null, "baseline before the put");
        foreach (var record in new[] { Full(1), Bare(2) })
        {
            record["machine"] = host.Id;
            await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(record));
            await Wait.UntilAsync(() => watcher.Relay.RegistrySnapshot?.Frames.FirstOrDefault(f => f.GetProperty("machine").GetString() == host.Id)
                is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty("record", out var r) && r.ValueKind == JsonValueKind.Object
                && JsonNode.DeepEquals(record, JsonNode.Parse(r.GetRawText())), $"seq {record["seq"]} as put");
        }
        await using var reader = await relay.ConnectAsync(token, "reader", "app");
        var bare = Bare(2);
        bare["machine"] = host.Id;
        Assert.True(JsonNode.DeepEquals(bare, JsonNode.Parse(Assert.Single(await reader.Relay.RegistryGetAsync()).GetProperty("record").GetRawText())));
        Assert.Null(watcher.Relay.RegistryStreamError);
    }}
