using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;

// Roster cut 5 (#6129): the host's lossless shard-carrier publication.
public sealed partial class FleetPublisherTests
{
    // The relay checks signature framing on the carrier, not device authority.
    static JsonElement ShardSign(JsonElement record)
    {
        var signed = JsonNode.Parse(record.GetRawText())!.AsObject();
        signed["sig"] = Codec.Base64Url(P256.Der(1, 1));
        return JsonSerializer.SerializeToElement(signed);
    }

    // Each group's parts joined in order, as a reader assembles them.
    static Dictionary<string, JsonElement> ShardGroups(IEnumerable<JsonElement> pages)
    {
        var parts = new Dictionary<string, SortedDictionary<int, byte[]>>(StringComparer.Ordinal);
        foreach (var page in pages)
        {
            var manifest = page.GetProperty("manifest"); var shards = page.GetProperty("shards");
            for (var i = 0; i < manifest.GetArrayLength(); i++)
            {
                var group = manifest[i].GetProperty("group").GetString()!;
                if (!parts.TryGetValue(group, out var data)) { parts[group] = data = new(); }
                Assert.True(data.TryAdd(manifest[i].GetProperty("part").GetInt32(), Convert.FromBase64String(shards[i].GetProperty("data").GetString()!)));
            }
        }
        return parts.ToDictionary(p => p.Key, p => JsonDocument.Parse(p.Value.Values.SelectMany(b => b).ToArray()).RootElement, StringComparer.Ordinal);
    }

    // The shard pages of one publication; its signed legacy companion, put first, is checked and returned separately.
    async Task<IReadOnlyList<JsonElement>> PublishShards(FleetPublisher publisher, bool force = false)
    {
        var before = sent.Count;
        Assert.True(await publisher.PublishAsync(Put, force: force, relaySupportsSessionId: true, relaySupportsPages: true, relaySupportsShards: true));
        var companion = sent[before];
        Assert.False(companion.TryGetProperty("view", out _));
        Assert.True(companion.GetProperty("truncated").GetBoolean());
        Assert.InRange(companion.GetProperty("sessions").GetArrayLength(), 0, 64);
        Assert.InRange(Encoding.UTF8.GetByteCount(companion.GetRawText()), 1, RegistryStreamProtocol.LegacyMaxRecordBytes);
        Assert.All(sent.Skip(before + 1), p => Assert.Equal(companion.GetProperty("seq").GetInt64(), p.GetProperty("seq").GetInt64()));
        return sent.Skip(before + 1).ToList();
    }

    // registryShardsV1: the relay pairs each revision's companion with its set, on the first publication (where it committed
    // as an ordinary record) and once a shard view is held (where it is staged, never shown alone).
    [Fact]
    public async Task Each_shard_revision_pairs_with_its_signed_legacy_companion_at_the_relay()
    {
        source.Sessions = [.. Enumerable.Range(1, 120).Select(NewSession)];
        var publisher = new FleetPublisher(source, "machine", time: time, sign: ShardSign);
        var registry = new SessionRegistry(time);
        for (var revision = 0; revision < 2; revision++)
        {
            var before = sent.Count;
            var pages = await PublishShards(publisher, force: true);
            Assert.True(pages.Count > 1);
            Assert.All(sent.Skip(before), r => Assert.Null(registry.Put("account", "machine", r)));
            Assert.Equal(sent[before].GetRawText(), registry.Legacy("account", "machine"));
            Assert.Equal(pages.Select(p => p.GetRawText()), registry.Read("account").Select(r => r.Json));
            Assert.Equal(64, JsonDocument.Parse(registry.Legacy("account", "machine")!).RootElement.GetProperty("sessions").GetArrayLength());
        }
    }

    [Fact]
    public async Task The_shard_carrier_publishes_every_row_with_no_row_or_page_cap_and_never_evicts_an_idle_one()
    {
        // 300 rows: past the legacy 64-row snapshot. The oldest is the one idle row, last in publication order.
        source.Sessions = [.. Enumerable.Range(1, 300).Select(i => NewSession(i) with { Status = i == 1 ? SessionStatus.Idle : SessionStatus.Working })];
        var pages = await PublishShards(new FleetPublisher(source, "machine", time: time, sign: ShardSign));

        Assert.True(pages.Count > 1);
        Assert.All(pages, p => Assert.InRange(Encoding.UTF8.GetByteCount(p.GetRawText()), 1, RosterShardEnvelope.MaxRecordBytes));
        Assert.All(pages, p => Assert.False(p.GetProperty("truncated").GetBoolean()));
        var registry = new SessionRegistry(time);
        foreach (var page in pages) { Assert.Null(registry.Put("account", "machine", page)); }
        Assert.Equal(pages.Count, registry.Read("account").Count);
        var rows = ShardGroups(pages);
        Assert.Equal(300, rows.Count);
        Assert.Equal(300, pages[0].GetProperty("groups").GetInt32());
        Assert.Single(rows.Values, r => r.GetProperty("state").GetString() == "idle");
    }

    [Fact]
    public async Task A_session_that_ended_is_absent_from_the_next_shard_revision()
    {
        var publisher = new FleetPublisher(source, "machine", time: time, sign: ShardSign);
        var first = ShardGroups(await PublishShards(publisher)).Keys.ToHashSet();
        Assert.Equal(3, first.Count);
        source.Sessions.RemoveAt(1);
        var next = ShardGroups(await PublishShards(publisher, force: true)).Keys.ToHashSet();
        Assert.Equal(2, next.Count);
        Assert.True(next.IsProperSubsetOf(first));
    }

    [Fact]
    public async Task Past_the_set_budget_the_host_heartbeats_an_empty_incomplete_page_rather_than_trimming()
    {
        source.Sessions = [.. Enumerable.Range(1, 15000).Select(NewSession)];
        var page = Assert.Single(await PublishShards(new FleetPublisher(source, "machine", time: time, sign: ShardSign)));
        Assert.True(page.GetProperty("truncated").GetBoolean());
        Assert.False(page.GetProperty("view").GetProperty("complete").GetBoolean());
        Assert.Equal(0, page.GetProperty("groups").GetInt32());
        Assert.Null(new SessionRegistry(time).Put("account", "machine", page));
    }

    [Fact]
    public async Task Two_sessions_with_one_row_id_are_two_groups()
    {
        // The 16-digit row id comes from the session ID's first digits; the group name comes from the whole ID.
        source.Sessions = [NewSession(1) with { Id = new string('a', 16) + "1" }, NewSession(2) with { Id = new string('a', 16) + "2" }];
        var pages = await PublishShards(new FleetPublisher(source, "machine", time: time, sign: ShardSign));
        Assert.Equal(2, ShardGroups(pages).Count);
        var registry = new SessionRegistry(time);
        Assert.All(sent, p => Assert.Null(registry.Put("account", "machine", p)));
    }

    [Fact]
    public async Task Without_a_signer_signing_custody_or_the_relay_flag_the_legacy_publication_is_unchanged()
    {
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, relaySupportsPages: true, relaySupportsShards: true));
        // A signer without enrolled custody returns records unsigned (FleetTrust.Sign).
        Assert.True(await new FleetPublisher(source, "machine", time: time, sign: r => r).PublishAsync(Put, relaySupportsPages: true, relaySupportsShards: true));
        Assert.True(await new FleetPublisher(source, "machine", time: time, sign: ShardSign).PublishAsync(Put, relaySupportsPages: true));
        Assert.All(sent, r => Assert.Equal(3, r.GetProperty("sessions").GetArrayLength()));
    }
    // The serving connection declares shard pages, so a relay streams this host other hosts' shard sets rather than refusing
    // its reads with update-needed; whether this host publishes shards stays the separate relaySupportsShards flag. It takes every
    // metadata group (#8996), so a projecting relay serves it records whole and it verifies their msig itself.
    [Fact]
    public void Production_host_connection_reads_shard_pages()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        Assert.Contains("\"host\", current.Token, streamRegistry: true, registryShards: true,\n                registryMetadata: RosterMetadataSignature.Groups);", program.ReplaceLineEndings("\n"));
    }

    // A relay that holds a connection's shard revision refuses its legacy records as stale until it reconnects, so a host that
    // loses signing custody after putting shards ends the connection (the exception escapes the poll) and puts nothing; the
    // next connection starts clear and publishes the legacy record.
    [Fact]
    public async Task Losing_the_carrier_after_shards_were_put_reconnects_instead_of_falling_back()
    {
        var custody = true;
        var publication = new FleetPublication(source, "machine", share: true, time: time, sign: r => custody ? ShardSign(r) : r);
        async Task Connection()
        {
            var ended = new TaskCompletionSource();
            await publication.RunAsync(async (r, ct) => { await Put(r, ct); ended.TrySetResult(); }, ended.Task, relaySupportsPages: true, relaySupportsShards: true);
        }
        await Connection();
        Assert.True(sent[^1].TryGetProperty("shards", out _));
        custody = false;
        var before = sent.Count;
        await Assert.ThrowsAsync<ShardFallbackReconnectException>(() => publication.PollAsync(Put, force: true, relaySupportsPages: true, relaySupportsShards: true));
        Assert.Equal(before, sent.Count);
        await Connection();
        Assert.Equal(3, sent[^1].GetProperty("sessions").GetArrayLength());
    }
    // Cut 5 to cut 6: what the host publishes, the relay admits, and another host reads back row for row.
    [Fact]
    public async Task A_published_shard_set_reads_back_whole_on_another_host()
    {
        source.Sessions = [.. Enumerable.Range(1, 120).Select(NewSession)];
        var pages = await PublishShards(new FleetPublisher(source, "machine", time: time, sign: ShardSign));
        var registry = new SessionRegistry(time);
        foreach (var page in sent) { Assert.Null(registry.Put("account", "machine", page)); }
        var record = new JsonObject
        {
            ["machine"] = "machine", ["epoch"] = JsonNode.Parse(pages[0].GetProperty("epoch").GetRawText()), ["seq"] = JsonNode.Parse(pages[0].GetProperty("seq").GetRawText()),
            ["at"] = JsonNode.Parse(pages[0].GetProperty("at").GetRawText()), ["view"] = JsonNode.Parse(pages[0].GetProperty("view").GetRawText()),
            ["shardPages"] = new JsonArray([.. registry.Read("account").Select(r => JsonNode.Parse(r.Json))]),
        };
        var frame = JsonSerializer.SerializeToElement(new JsonObject { ["machine"] = "machine", ["online"] = true, ["record"] = record });
        var machine = Assert.Single(RelayFleetRoster.Parse([frame]));
        Assert.Equal(120, machine.Sessions.Count);
        Assert.False(machine.Truncated);
        Assert.All(machine.PageComplete!, Assert.True);
    }
}