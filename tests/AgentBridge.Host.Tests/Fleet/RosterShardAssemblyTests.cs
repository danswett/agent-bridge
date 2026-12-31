using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using AgentBridge.Transport;
using Xunit;

// Roster cut 6 (#6121): the host assembles a machine's shard-carrier pages as one immutable revision.
public sealed class RosterShardAssemblyTests
{
    const string Machine = "machine-a", At = "2026-12-12T08:00:00Z";

    static JsonObject Row(int i) => new()
    {
        ["id"] = $"{i:x16}", ["node"] = $"agent_bridge_{i:x16}", ["state"] = "idle", ["since"] = At,
    };

    // Groups packed in contiguous blocks over `pages` pages (at most four parts a page); `split` halves the first group.
    internal static List<JsonObject> Pages(IReadOnlyList<(string Group, string Json)> groups, int pages, long revision = 7, string scope = RelayFleetRoster.ShardScope, bool complete = true, bool split = false, string machine = Machine)
    {
        var parts = groups.SelectMany((g, n) =>
        {
            var bytes = Encoding.UTF8.GetBytes(g.Json);
            byte[][] chunks = split && n == 0 ? [bytes[..(bytes.Length / 2)], bytes[(bytes.Length / 2)..]] : [bytes];
            return chunks.Select((data, p) => (g.Group, Part: p, Parts: chunks.Length, Data: data));
        }).ToList();        var result = new List<JsonObject>();
        for (var index = 0; index < pages; index++)
        {
            var mine = parts.Where((_, i) => (long)i * pages / parts.Count == index).ToList();
            var view = new JsonObject
            {
                ["scope"] = scope, ["generation"] = "0123456789abcdef", ["revision"] = revision, ["complete"] = complete,
                ["page"] = new JsonObject { ["snapshot"] = $"s{revision}", ["index"] = index, ["complete"] = true, ["next"] = index + 1 < pages ? $"p{index + 1}" : null },
            };
            result.Add(new JsonObject
            {
                ["v"] = 1, ["machine"] = machine, ["epoch"] = "0123456789abcdef", ["seq"] = revision, ["at"] = At, ["truncated"] = !complete,
                ["page"] = index, ["pages"] = pages, ["view"] = view, ["groups"] = groups.Count,
                ["manifest"] = new JsonArray([.. mine.Select(s => (JsonNode)new JsonObject { ["group"] = s.Group, ["part"] = s.Part, ["parts"] = s.Parts,
                    ["bytes"] = s.Data.Length, ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(s.Data)) })]),
                ["shards"] = new JsonArray([.. mine.Select(s => (JsonNode)new JsonObject { ["view"] = view.DeepClone(), ["group"] = s.Group, ["part"] = s.Part,
                    ["data"] = Convert.ToBase64String(s.Data) })]),
                ["sig"] = Codec.Base64Url(P256.Der(1, 1)),
            });
        }
        return result;
    }

    internal static List<(string, string)> Roster(int rows) =>
        [.. Enumerable.Range(1, rows).Select(i => ($"session-{i:x64}", Row(i).ToJsonString())), ("launch", """{"v":1}""")];

    // Frames as the registry cache hands them over: one frame whose record holds every page.
    static FleetMachine Read(IReadOnlyList<JsonObject> pages, RosterVerifier? roster = null)
    {
        var record = pages.Count == 1 ? pages[0] : new JsonObject
        {
            ["machine"] = Machine, ["epoch"] = pages[0]["epoch"]!.DeepClone(), ["seq"] = pages[0]["seq"]!.DeepClone(), ["at"] = At,
            ["truncated"] = pages[0]["truncated"]!.DeepClone(), ["view"] = pages[0]["view"]!.DeepClone(), ["groups"] = pages[0]["groups"]!.DeepClone(),
            ["shardPages"] = new JsonArray([.. pages.Select(p => (JsonNode)p.DeepClone())]),
        };
        var frame = JsonSerializer.SerializeToElement(new JsonObject { ["machine"] = Machine, ["online"] = true, ["record"] = record });
        return Assert.Single(RelayFleetRoster.Parse([frame], healthRoster: roster));
    }

    [Fact]
    public void A_whole_revision_reads_every_row_complete_per_machine_and_per_page()
    {
        var machine = Read(Pages(Roster(5), pages: 3, split: true));
        Assert.Equal(5, machine.Sessions.Count);
        Assert.All(machine.Sessions, s => Assert.Equal("idle", s.State));
        Assert.False(machine.Truncated);
        Assert.Equal([true, true, true], machine.PageComplete);
        Assert.True(machine.HasRegistryRecord);
    }

    [Theory]
    [InlineData("view.revision", "8")]
    [InlineData("view.generation", "\"fedcba9876543210\"")]
    [InlineData("view.page.snapshot", "\"other\"")]
    [InlineData("seq", "8")]
    public void A_page_from_another_revision_yields_no_rows_and_reads_incomplete(string path, string json)
    {
        var pages = Pages(Roster(4), pages: 2);
        var keys = path.Split('.');
        JsonNode node = pages[1];
        foreach (var key in keys[..^1]) { node = node[key]!; }
        node[keys[^1]] = JsonNode.Parse(json);
        // Its shards repeat the page's view, so the page itself stays well formed; only the set mixes revisions.
        foreach (var shard in pages[1]["shards"]!.AsArray()) { shard!["view"] = pages[1]["view"]!.DeepClone(); }
        var machine = Read(pages);
        Assert.Empty(machine.Sessions);
        Assert.True(machine.Truncated);
        Assert.Null(machine.PageComplete);
    }

    // Completeness is each machine's own: one machine's incomplete view never marks another's, and a page that does not
    // certify its own coverage is refused with its whole set.
    [Fact]
    public void Completeness_is_recorded_per_machine_and_per_page_never_fleet_wide()
    {
        var partial = Read(Pages(Roster(4), pages: 2, complete: false));
        Assert.True(partial.Truncated);
        Assert.Equal(4, partial.Sessions.Count);
        Assert.Equal([true, true], partial.PageComplete);
        var whole = Read(Pages(Roster(2), pages: 1));
        Assert.False(whole.Truncated);
        Assert.Equal([true], whole.PageComplete);

        var uncertified = Pages(Roster(4), pages: 2);
        uncertified[1]["view"]!["page"]!["complete"] = false;
        foreach (var shard in uncertified[1]["shards"]!.AsArray()) { shard!["view"] = uncertified[1]["view"]!.DeepClone(); }
        var refused = Read(uncertified);
        Assert.Empty(refused.Sessions);
        Assert.True(refused.Truncated);
        Assert.Null(refused.PageComplete);
    }
    [Fact]
    public void Another_projection_or_a_revoked_signer_admits_no_rows()
    {
        var foreign = Read(Pages(Roster(3), pages: 1, scope: "other-projection"));
        Assert.Empty(foreign.Sessions);
        Assert.True(foreign.Truncated);
        // A device roster that no longer serves this machine's host key (revoked, or never enrolled) admits none of its pages.
        var revoked = Read(Pages(Roster(3), pages: 2), new RosterVerifier(RosterFixture.Account, RosterFixture.Generation, () => TimeSpan.Zero) { AcceptHostSign = true });
        Assert.Empty(revoked.Sessions);
        Assert.True(revoked.Truncated);
    }

    [Fact]
    public void A_missing_part_never_shows_a_partial_row()
    {
        // Five parts over two pages: page 0 holds both halves of the first group; drop the second half.
        var pages = Pages(Roster(3), pages: 2, split: true);
        pages[0]["manifest"]!.AsArray().RemoveAt(1);
        pages[0]["shards"]!.AsArray().RemoveAt(1);
        var machine = Read(pages);
        Assert.Empty(machine.Sessions);
        Assert.True(machine.Truncated);
    }

    // The registry cache keeps a shard set past the legacy 32-page count, and never assembles one across revisions.
    [Fact]
    public void The_registry_cache_assembles_one_revision_of_any_page_count_and_resyncs_on_a_mixed_set()
    {
        var cache = new RelayRegistryCache();
        var resyncs = 0;
        cache.ResyncNeeded += () => resyncs++;
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(),
            [JsonSerializer.SerializeToElement(new { t = "registry", generation = "aaaaaaaaaaaaaaaa", revision = 0, known = Array.Empty<object>() })]));
        var revision = 0L;
        void Apply(JsonObject page) => cache.ApplyChanged(JsonSerializer.SerializeToElement(new JsonObject
        { ["t"] = "registry-changed", ["machine"] = Machine, ["online"] = true, ["record"] = page.DeepClone(), ["generation"] = "aaaaaaaaaaaaaaaa", ["revision"] = ++revision }));
        foreach (var page in Pages(Roster(39), pages: 40)) { Apply(page); }
        Assert.Equal(0, resyncs);
        var frame = Assert.Single(cache.Snapshot!.Frames);
        Assert.Equal(40, frame.GetProperty("record").GetProperty("shardPages").GetArrayLength());
        Assert.Equal(39, Assert.Single(RelayFleetRoster.Parse([frame])).Sessions.Count);

        var mixed = Pages(Roster(4), pages: 2, revision: 9);
        mixed[1]["view"]!["revision"] = 10;
        Apply(mixed[0]);
        Apply(mixed[1]);
        Assert.Equal(1, resyncs);
    }
    // #9117 review: a shard row is checked with every group the host validates, not only the ones the relay advertises.
    [Fact]
    public void A_shard_row_carrying_any_validated_metadata_group_keeps_the_machine_and_its_metadata()
    {
        string[] metadata = [AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Shared, AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Provenance,
            AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Meter];
        var rows = metadata.Select((m, i) =>
        {
            var row = JsonNode.Parse(AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Record(m, i == 0 ? "builder-7" : null).GetProperty("sessions")[0].GetRawText())!;
            row["id"] = $"{i + 1:x16}";
            row["node"] = $"agent_bridge_{i + 1:x16}";
            return ($"session-{i + 1:x64}", row.ToJsonString());
        }).ToList();
        var machine = Read(Pages([.. rows, ("launch", """{"v":1}""")], pages: 2));
        Assert.False(machine.Truncated);
        Assert.Equal(3, machine.Sessions.Count);
        Assert.All(machine.Sessions, s => Assert.NotNull(s.Metadata));
    }

    // #9118 review: shard rows read metadata as ReadSession does, so a group the host does not know keeps the machine.
    [Fact]
    public void A_shard_row_with_a_group_the_host_does_not_know_keeps_the_machine_and_drops_the_group()
    {
        var shared = AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Shared;
        var row = JsonNode.Parse(AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Record(shared.Insert(shared.Length - 1, AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Future), "builder-7")
            .GetProperty("sessions")[0].GetRawText())!;
        row["id"] = $"{1:x16}";
        row["node"] = $"agent_bridge_{1:x16}";
        var machine = Read(Pages([($"session-{1:x64}", row.ToJsonString()), ("launch", """{"v":1}""")], pages: 1));
        Assert.False(machine.Truncated);
        Assert.Equal(shared, Assert.Single(machine.Sessions).Metadata!.Value.GetRawText());
    }

    // #9117 review: shard rows are parsed from the relay's bytes, not re-encoded, so their metadata is budgeted on those bytes.
    [Fact]
    public void A_shard_row_whose_metadata_is_over_budget_only_as_sent_refuses_its_machine()
    {
        var row = JsonNode.Parse(AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Record(AgentBridge.Transport.Tests.RegistryRoleMetadataTests.Shared, "builder-7").GetProperty("sessions")[0].GetRawText())!;
        row["id"] = "00000000000000aa";
        row["node"] = "agent_bridge_00000000000000aa";
        var text = row.ToJsonString();
        var at = text.IndexOf("\"metadata\":{", StringComparison.Ordinal) + "\"metadata\":{".Length;
        Assert.True(at > "\"metadata\":{".Length);
        var padded = text[..at] + new string(' ', 1100) + text[at..];
        var machine = Read(Pages([("session-" + new string('c', 64), padded), .. Roster(2)], pages: 1));
        Assert.True(machine.Truncated);
        Assert.Empty(machine.Sessions);
        Assert.Equal(3, Read(Pages([("session-" + new string('c', 64), text), .. Roster(2)], pages: 1)).Sessions.Count);
    }
    [Theory]
    [InlineData("{}")]
    [InlineData("""{"id":"00000000000000aa","node":null,"state":"idle","since":"2026-12-12T08:00:00Z"}""")]
    [InlineData("""{"id":"00000000000000aa","node":"agent_bridge_00000000000000aa","state":"idle","since":"2026-12-12T08:00:00Z","compactions":-1}""")]
    [InlineData("""{"id":"00000000000000aa","node":"agent_bridge_00000000000000aa","state":"idle","since":"2026-12-12T08:00:00Z","prompt":"x"}""")]
    public void A_group_that_is_not_a_session_row_refuses_only_its_machine(string row)
    {
        var bad = Pages([("session-" + new string('b', 64), row), .. Roster(2)], pages: 1);
        var good = Pages(Roster(2), pages: 1, machine: "machine-b");
        JsonElement Frame(JsonObject page) => JsonSerializer.SerializeToElement(new JsonObject { ["machine"] = page["machine"]!.DeepClone(), ["online"] = true, ["record"] = page.DeepClone() });
        var machines = RelayFleetRoster.Parse([Frame(bad[0]), Frame(good[0])]);
        Assert.Empty(machines[0].Sessions);
        Assert.True(machines[0].Truncated);
        Assert.Equal(2, machines[1].Sessions.Count);
    }
}