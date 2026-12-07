using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

public sealed class RosterViewVectorTests
{
    readonly JsonObject vectors = VectorFiles.Read("roster-views.json");
    static int Number(JsonNode node, string key) => node[key]!.GetValue<int>();
    static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();
    static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    static void Require(bool condition, string reason)
    {
        if (!condition) { throw new InvalidDataException(reason); }
    }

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
                entries.Add((new() { ["group"] = group, ["part"] = part, ["parts"] = parts,
                    ["bytes"] = data.Length, ["sha256"] = Hash(data) },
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
            pages.Add(new() { ["view"] = view, ["groups"] = Number(recipe, "groups"),
                ["manifest"] = manifest, ["shards"] = shards });
        }
        return pages;
    }

    // Reference oracle only: no relay admission, publisher or consumer is enabled by these vectors.
    static Dictionary<string, byte[]> Replay(IReadOnlyList<JsonObject> pages)
    {
        Require(pages.Count > 0, "missing-page");
        var first = pages[0]["view"]!;
        var groups = new Dictionary<string, SortedDictionary<int, byte[]>>();
        var totals = new Dictionary<string, int>();
        for (var index = 0; index < pages.Count; index++)
        {
            var page = pages[index];
            var view = page["view"]!;
            foreach (var key in new[] { "scope", "generation", "revision" })
            { Require(JsonNode.DeepEquals(first[key], view[key]), "mixed-view"); }
            Require(view["revision"]!.GetValue<long>() >= 0, "revision");
            Require(view["complete"]!.GetValue<bool>() && view["page"]!["complete"]!.GetValue<bool>(), "incomplete");
            Require(JsonNode.DeepEquals(first["page"]!["snapshot"], view["page"]!["snapshot"]), "mixed-snapshot");
            Require(Number(view["page"]!, "index") == index, "missing-page");
            Require(view["page"]!["next"]?.GetValue<string>() ==
                (index + 1 < pages.Count ? $"page-{index + 1}" : null), "continuation");
            Require(Number(page, "groups") == Number(pages[0], "groups"), "group-count");
            var manifest = page["manifest"]!.AsArray();
            var shards = page["shards"]!.AsArray();
            Require(manifest.Count <= 4 && manifest.Count == shards.Count, "coverage");
            for (var i = 0; i < manifest.Count; i++)
            {
                var item = manifest[i]!;
                var shard = shards[i]!;
                Require(JsonNode.DeepEquals(view, shard["view"]), "mixed-shard");
                var group = Text(item, "group");
                var part = Number(item, "part");
                var total = Number(item, "parts");
                Require(group == Text(shard, "group") && part == Number(shard, "part"), "coverage");
                Require(total > 0 && part >= 0 && part < total, "part");
                if (!groups.TryGetValue(group, out var pieces))
                { groups.Add(group, pieces = new()); totals.Add(group, total); }
                Require(totals[group] == total && !pieces.ContainsKey(part), "duplicate-or-conflicting-part");
                var data = Convert.FromBase64String(Text(shard, "data"));
                Require(data.Length is > 0 and <= 8192 && data.Length == Number(item, "bytes"), "bytes");
                Require(Hash(data) == Text(item, "sha256"), "hash");
                pieces.Add(part, data);
            }
        }
        Require(groups.Count == Number(pages[0], "groups"), "group-count");
        foreach (var (group, pieces) in groups) { Require(pieces.Count == totals[group], "missing-part"); }
        return groups.ToDictionary(g => g.Key, g => g.Value.Values.SelectMany(b => b).ToArray());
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
            foreach (var page in pages)
            {
                Assert.InRange(Encoding.UTF8.GetByteCount(page.ToJsonString()), 1, 60000);
                var manifest = new JsonObject { ["view"] = page["view"]!.DeepClone(),
                    ["groups"] = page["groups"]!.DeepClone(), ["manifest"] = page["manifest"]!.DeepClone() };
                var signedManifest = new JsonObject { ["record"] = manifest, ["sig"] = new string('s', 96) };
                Assert.InRange(Encoding.UTF8.GetByteCount(signedManifest.ToJsonString()), 1, 16 * 1024);
                foreach (var shard in page["shards"]!.AsArray())
                {
                    // Reserve the existing maximum DER signature representation and wrapper.
                    var signed = new JsonObject { ["record"] = shard!.DeepClone(), ["sig"] = new string('s', 96) };
                    Assert.InRange(Encoding.UTF8.GetByteCount(signed.ToJsonString()), 1, 16 * 1024);
                    var frame = new JsonObject { ["t"] = "registry", ["record"] = signed };
                    Assert.InRange(Encoding.UTF8.GetByteCount(frame.ToJsonString()), 1, 24 * 1024);
                }
            }
        }
    }

    [Fact]
    public void Literal_wire_page_replays_without_a_recipe_or_numeric_precision_loss()
    {
        var page = vectors["example"]!.DeepClone().AsObject();
        Assert.Equal(9007199254740993L, page["view"]!["revision"]!.GetValue<long>());
        Assert.Equal(Encoding.UTF8.GetBytes("{\"value\":\"x\"}"), Replay([page])["group-0"]);
    }

    [Fact]
    public void Incomplete_or_mixed_vectors_cannot_claim_a_complete_scope()
    {
        var recipe = vectors["valid"]!.AsArray().Single(r => Text(r!, "name") == "oversized-utf8");
        foreach (var refusal in vectors["refused"]!.AsArray())
        {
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
                case "group-count": page["groups"] = 2; break;
                case "shard-view": shard["view"]!["scope"] = "another-scope"; break;
                default: throw new InvalidDataException("unknown refusal mutation");
            }
            var error = Assert.Throws<InvalidDataException>(() => Replay(pages));
            Assert.Equal(Text(refusal!, "reason"), error.Message);
        }
    }
}
