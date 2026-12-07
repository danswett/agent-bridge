using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

public sealed class RosterViewVectorTests
{
    readonly JsonObject vectors = VectorFiles.Read("roster-views.json");
    static int Number(JsonNode node, string key) => node[key] is JsonValue value && value.TryGetValue<int>(out var n)
        ? n : throw new InvalidDataException("integer");
    static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();
    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    static long Count(JsonNode node, string key, string reason)
    {
        if (node[key] is JsonValue value && value.TryGetValue<long>(out var n) && n >= 0) { return n; }
        throw new InvalidDataException(reason);
    }
    static bool Id(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var id)
        && id.Length is >= 1 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
    static void Require(bool condition, string reason)
    {
        if (!condition) { throw new InvalidDataException(reason); }
    }
    static void Closed(JsonNode node, params string[] keys) =>
        Require(node is JsonObject obj && obj.All(p => keys.Contains(p.Key)), "members");

    static Dictionary<string, byte[]> Sources(JsonNode recipe) =>
        Enumerable.Range(0, Number(recipe, "groups")).ToDictionary(i => $"group-{i}",
            _ => Encoding.UTF8.GetBytes("{\"value\":\"" +
                string.Concat(Enumerable.Repeat(Text(recipe, "text"), Number(recipe, "repeat"))) + "\"}"));

    List<JsonObject> Pages(JsonNode recipe)
    {
        var entries = new List<(JsonObject Manifest, JsonObject Shard)>();
        var size = Number(recipe, "partBytes");
        foreach (var (group, bytes) in Sources(recipe))
        {
            var parts = (bytes.Length + size - 1) / size;
            for (var part = 0; part < parts; part++)
            {
                var data = bytes.Skip(part * size).Take(size).ToArray();
                entries.Add((new()
                {
                    ["group"] = group,
                    ["part"] = part,
                    ["parts"] = parts,
                    ["bytes"] = data.Length,
                    ["sha256"] = Hash(data)
                },
                    new() { ["group"] = group, ["part"] = part, ["data"] = Convert.ToBase64String(data) }));
            }
        }
        var pages = new List<JsonObject>();
        var perPage = Number(recipe, "perPage");
        var count = Math.Max(1, (entries.Count + perPage - 1) / perPage);
        for (var index = 0; index < count; index++)
        {
            var view = vectors["view"]!.DeepClone();
            view["page"]!["index"] = index;
            view["page"]!["next"] = index + 1 < count ? $"page-{index + 1}" : null;
            var manifest = new JsonArray();
            var shards = new JsonArray();
            foreach (var entry in entries.Skip(index * perPage).Take(perPage))
            {
                manifest.Add(entry.Manifest);
                entry.Shard["view"] = view.DeepClone();
                shards.Add(entry.Shard);
            }
            pages.Add(new()
            {
                ["view"] = view,
                ["groups"] = (long)Number(recipe, "groups"),
                ["manifest"] = manifest,
                ["shards"] = shards
            });
        }
        return pages;
    }

    // Reference oracle only: no relay admission, publisher or consumer is enabled by these vectors.
    static Dictionary<string, byte[]> Replay(IReadOnlyList<JsonObject> pages)
    {
        Require(pages.Count > 0, "missing-page");
        var first = pages[0]["view"]!;
        var groupCount = Count(pages[0], "groups", "group-count");
        Require(groupCount != 0 || pages.Count == 1, "empty-pages");
        var groups = new Dictionary<string, SortedDictionary<int, byte[]>>();
        var totals = new Dictionary<string, int>();
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            Closed(page, "view", "groups", "manifest", "shards");
            var view = page["view"]!;
            Closed(view, "scope", "generation", "revision", "complete", "page");
            Closed(view["page"]!, "snapshot", "index", "next", "complete");
            Require(Id(view["scope"]) && Id(view["generation"]) && Id(view["page"]!["snapshot"])
                && (view["page"]!["next"] is null || Id(view["page"]!["next"])), "id");
            foreach (var key in new[] { "scope", "generation", "revision" })
            { Require(JsonNode.DeepEquals(first[key], view[key]), "mixed-view"); }
            _ = Count(view, "revision", "revision");
            Require(view["complete"]!.GetValue<bool>() && view["page"]!["complete"]!.GetValue<bool>(), "incomplete");
            Require(JsonNode.DeepEquals(first["page"]!["snapshot"], view["page"]!["snapshot"]), "mixed-snapshot");
            Require(Number(view["page"]!, "index") == index, "missing-page");
            Require(view["page"]!["next"]?.GetValue<string>() ==
                (index + 1 < pages.Count ? $"page-{index + 1}" : null), "continuation");
            Require(Count(page, "groups", "group-count") == groupCount, "group-count");
            var manifest = page["manifest"]!.AsArray();
            var shards = page["shards"]!.AsArray();
            Require(manifest.Count <= 4 && manifest.Count == shards.Count, "coverage");
            for (var i = 0; i < manifest.Count; i++)
            {
                var item = manifest[i]!;
                var shard = shards[i]!;
                Closed(item, "group", "part", "parts", "bytes", "sha256");
                Closed(shard, "view", "group", "part", "data");
                Require(JsonNode.DeepEquals(view, shard["view"]), "mixed-shard");
                var group = Text(item, "group");
                Require(Id(item["group"]), "id");
                var part = Number(item, "part");
                var total = Number(item, "parts");
                Require(group == Text(shard, "group") && part == Number(shard, "part"), "coverage");
                Require(total > 0 && part >= 0 && part < total, "part");
                if (!groups.TryGetValue(group, out var pieces))
                { groups.Add(group, pieces = new()); totals.Add(group, total); }
                Require(totals[group] == total && !pieces.ContainsKey(part), "duplicate-or-conflicting-part");
                byte[] data;
                try { data = Convert.FromBase64String(Text(shard, "data")); }
                catch (FormatException) { throw new InvalidDataException("base64"); }
                Require(Convert.ToBase64String(data) == Text(shard, "data"), "base64");
                Require(data.Length is > 0 and <= 8192 && data.Length == Number(item, "bytes"), "bytes");
                Require(Hash(data) == Text(item, "sha256"), "hash");
                pieces.Add(part, data);
            }
        }
        Require(groups.Count == groupCount, "group-count");
        foreach (var (group, pieces) in groups) { Require(pieces.Count == totals[group], "missing-part"); }
        var result = groups.ToDictionary(g => g.Key, g => g.Value.Values.SelectMany(b => b).ToArray());
        foreach (var bytes in result.Values)
        {
            string json;
            try { json = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { throw new InvalidDataException("group-utf8"); }
            try
            {
                using var document = JsonDocument.Parse(json, new() { AllowDuplicateProperties = false });
                Require(document.RootElement.ValueKind == JsonValueKind.Object, "group-json");
            }
            catch (JsonException) { throw new InvalidDataException("group-json"); }
        }
        return result;
    }

    static int Bytes(JsonNode value) => Encoding.UTF8.GetByteCount(value.ToJsonString());

    static void CheckSizeBound(JsonObject original)
    {
        var page = original.DeepClone();
        var view = page["view"]!;
        foreach (var key in new[] { "scope", "generation" }) { view[key] = new string('x', 128); }
        view["revision"] = long.MaxValue;
        view["complete"] = false;
        view["page"]!["complete"] = false;
        foreach (var key in new[] { "snapshot", "next" }) { view["page"]![key] = new string('x', 128); }
        view["page"]!["index"] = int.MaxValue;
        page["groups"] = long.MaxValue;
        foreach (var entry in page["manifest"]!.AsArray().Concat(page["shards"]!.AsArray()))
        {
            entry!["group"] = new string('g', 128);
            entry["part"] = int.MaxValue;
            if (entry["parts"] is not null) { entry["parts"] = int.MaxValue; }
            else { entry["view"] = view.DeepClone(); entry["sig"] = new string('s', 96); }
        }
        var manifest = new JsonObject
        {
            ["view"] = view.DeepClone(),
            ["groups"] = long.MaxValue,
            ["manifest"] = page["manifest"]!.DeepClone(),
            ["sig"] = new string('s', 96)
        };
        Assert.InRange(Bytes(manifest), 1, 16 * 1024);
        foreach (var shard in page["shards"]!.AsArray())
        {
            Assert.InRange(Bytes(shard!), 1, 16 * 1024);
            var frame = JsonSerializer.SerializeToNode(new
            {
                t = "registry",
                id = long.MinValue,
                machine = new string('m', 32),
                name = new string('M', 64),
                online = false,
                lastSeen = "2026-12-01T20:00:00Z",
                record = shard,
                part = int.MaxValue,
                of = int.MaxValue,
                generation = new string('x', 128),
                revision = long.MaxValue
            })!;
            Assert.InRange(Bytes(frame), 1, 24 * 1024);
        }
        var reply = new JsonObject { ["re"] = long.MinValue, ["ok"] = true, ["result"] = page };
        Assert.InRange(Bytes(reply) + Bytes(manifest), 1, 60000);
    }

    [Fact]
    public void View_vectors_preserve_every_group_byte_across_bounded_pages()
    {
        foreach (var recipe in vectors["valid"]!.AsArray())
        {
            var pages = Pages(recipe!);
            Assert.Equal(Number(recipe!, "pages"), pages.Count);
            var actual = Replay(pages);
            foreach (var (group, bytes) in Sources(recipe!)) { Assert.Equal(bytes, actual[group]); }
            foreach (var page in pages) { CheckSizeBound(page); }
        }
    }

    [Fact]
    public void A_split_code_point_decodes_only_after_reassembly()
    {
        var recipe = vectors["valid"]!.AsArray().Single(r => Text(r!, "name") == "oversized-utf8");
        var pages = Pages(recipe!);
        var fragment = Convert.FromBase64String(Text(pages[0]["shards"]![0]!, "data"));
        Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(fragment));
        Assert.Equal(Sources(recipe!)["group-0"], Replay(pages)["group-0"]);
    }

    [Fact]
    public void Literal_wire_page_replays_without_a_recipe_or_numeric_precision_loss()
    {
        var page = vectors["example"]!.DeepClone().AsObject();
        Assert.Equal(9007199254740993L, page["view"]!["revision"]!.GetValue<long>());
        Assert.Equal(Encoding.UTF8.GetBytes("{\"value\":\"x\"}"), Replay([page])["group-0"]);
    }

    public static IEnumerable<object[]> RefusalNames() => VectorFiles.Read("roster-views.json")["refused"]!
        .AsArray().Select(r => new object[] { Text(r!, "mutation") });

    [Theory]
    [MemberData(nameof(RefusalNames))]
    public void Incomplete_or_mixed_vectors_cannot_claim_a_complete_scope(string mutation)
    {
        var recipe = vectors["valid"]!.AsArray().Single(r => Text(r!, "name") == "oversized-utf8");
        var refusal = vectors["refused"]!.AsArray().Single(r => Text(r!, "mutation") == mutation);
        var pages = Pages(recipe!);
        var page = pages[1];
        var manifest = page["manifest"]!.AsArray();
        var shard = page["shards"]![0]!;
        switch (Text(refusal!, "mutation"))
        {
            case "scope": page["view"]!["scope"] = "another-scope"; break;
            case "generation": page["view"]!["generation"] = "another-generation"; break;
            case "revision": page["view"]!["revision"] = 9007199254740994L; break;
            case "negative-revision":
                foreach (var p in pages) { p["view"]!["revision"] = -1L; }
                break;
            case "snapshot": page["view"]!["page"]!["snapshot"] = "another-snapshot"; break;
            case "missing-page": pages.RemoveAt(1); break;
            case "continuation": pages[0]["view"]!["page"]!["next"] = null; break;
            case "incomplete": page["view"]!["complete"] = false; break;
            case "partial-page": page["view"]!["page"]!["complete"] = false; break;
            case "missing-shard": page["shards"]!.AsArray().Clear(); break;
            case "missing-part": manifest.Clear(); page["shards"]!.AsArray().Clear(); break;
            case "duplicate": manifest.Add(manifest[0]!.DeepClone()); page["shards"]!.AsArray().Add(shard.DeepClone()); break;
            case "parts": manifest[0]!["parts"] = 4; break;
            case "hash": manifest[0]!["sha256"] = new string('0', 64); break;
            case "bytes": manifest[0]!["bytes"] = 0; break;
            case "group-count": page["groups"] = 2L; break;
            case "shard-view": shard["view"]!["scope"] = "another-scope"; break;
            case "invalid-id": page["view"]!["scope"] = ""; break;
            case "long-id": manifest[0]!["group"] = new string('g', 129); break;
            case "id-character": manifest[0]!["group"] = "bad/id"; break;
            case "empty-pages":
                foreach (var p in pages) { p["groups"] = 0L; p["manifest"] = new JsonArray(); p["shards"] = new JsonArray(); }
                break;
            case "descriptor-bound":
                while (manifest.Count < 5) { manifest.Add(manifest[0]!.DeepClone()); page["shards"]!.AsArray().Add(shard.DeepClone()); }
                break;
            case "part-range": manifest[0]!["part"] = 3; shard["part"] = 3; break;
            case "base64": shard["data"] = "="; break;
            case "base64-whitespace": shard["data"] = " " + Text(shard, "data"); break;
            case "base64-trailing-bits": shard["data"] = "Zh=="; break;
            case "wide-group-count":
                foreach (var p in pages) { p["groups"] = long.MaxValue; }
                break;
            case "negative-group-count": pages[0]["groups"] = -1L; break;
            case "fractional-group-count": pages[0]["groups"] = 0.5; break;
            case "unknown-page": page["extra"] = true; break;
            case "unknown-view": page["view"]!["extra"] = true; break;
            case "unknown-page-fence": page["view"]!["page"]!["extra"] = true; break;
            case "unknown-descriptor": manifest[0]!["extra"] = true; break;
            case "unknown-shard": shard["extra"] = true; break;
            case "wide-index": page["view"]!["page"]!["index"] = 2147483648L; break;
            case "wide-part": manifest[0]!["part"] = 2147483648L; break;
            case "wide-parts": manifest[0]!["parts"] = 2147483648L; break;
            case "wide-bytes": manifest[0]!["bytes"] = 2147483648L; break;
            case "group-duplicate":
            case "nested-group-duplicate":
                pages = [vectors["example"]!.DeepClone().AsObject()];
                var duplicate = Encoding.UTF8.GetBytes(Text(refusal!, "json"));
                pages[0]["shards"]![0]!["data"] = Convert.ToBase64String(duplicate);
                pages[0]["manifest"]![0]!["bytes"] = duplicate.Length;
                pages[0]["manifest"]![0]!["sha256"] = Hash(duplicate);
                break;
            case "group-utf8":
            case "group-json":
                var damagedShard = pages[0]["shards"]![0]!;
                var damaged = Convert.FromBase64String(Text(damagedShard, "data"));
                damaged[0] = Text(refusal!, "mutation") == "group-utf8" ? (byte)255 : (byte)0;
                damagedShard["data"] = Convert.ToBase64String(damaged);
                pages[0]["manifest"]![0]!["sha256"] = Hash(damaged);
                break;
            default: throw new InvalidDataException("unknown refusal mutation");
        }
        var error = Assert.Throws<InvalidDataException>(() => Replay(pages));
        Assert.Equal(Text(refusal!, "reason"), error.Message);
    }
}
