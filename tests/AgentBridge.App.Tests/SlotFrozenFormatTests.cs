using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8413 B7 (H18): the bridge release is installed by today's slot install, and a converted machine keeps today's root
// launcher until #8402 replaces it. That launcher reads the install root's slot files strictly, refusing any member it
// does not know, so the bridge release must write them exactly as tests/fixtures/updates/frozen-slot-formats.json has them.
public sealed partial class SlotPreparationTests
{
    static readonly JsonObject Frozen = JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "updates", "frozen-slot-formats.json")))!.AsObject();

    [Fact]
    public void Todays_writers_keep_the_frozen_launchers_slot_formats()
    {
        var store = new SlotPointer(Root);
        store.Publish(PointerTarget("old"));
        var next = PointerTarget("new");
        store.Publish(next);
        using (store.Read()) { }
        Assert.Null(SlotActivation.Set(Root, true, static () => null, new FakeTimeProvider(DateTimeOffset.Parse("2025-12-18T09:00:00Z"))));
        var written = new Dictionary<string, string>
        {
            ["active-slot.json"] = PointerFile,
            ["slot.verified.json"] = Path.Combine(Root, next.Slot.RelativePath) + ".verified.json",
            ["slot-activation.json"] = Path.Combine(Root, SlotActivation.FileName),
        }.ToDictionary(p => p.Key, p => File.ReadAllText(p.Value));
        LegacyFile();
        store.RestoreLegacy(2, 3);
        written["slot-generation.json"] = File.ReadAllText(Path.Combine(Root, "slot-generation.json"));

        foreach (var (name, json) in written)
        {
            Assert.True(Shape(Frozen[name]).SequenceEqual(Shape(JsonNode.Parse(json))),
                $"{name} no longer has the frozen launcher's shape (H18):\n{json}");
        }
        Assert.Equal(Frozen["active-slot.json"]!["Current"]!["Slot"]!["Digest"]!["Algorithm"]!.GetValue<string>(),
            JsonNode.Parse(written["active-slot.json"])!["Current"]!["Slot"]!["Digest"]!["Algorithm"]!.GetValue<string>());
    }

    [Fact]
    public void Todays_readers_take_the_frozen_slot_files_and_refuse_an_added_member()
    {
        Directory.CreateDirectory(Root);
        void Write(string name, JsonNode? node) => File.WriteAllText(Path.Combine(Root, name), node!.ToJsonString());
        foreach (var name in new[] { "active-slot.json", "slot-generation.json", "slot-activation.json" }) { Write(name, Frozen[name]!.DeepClone()); }
        var store = new SlotPointer(Root);
        Assert.Equal(2, store.Generation());
        Assert.Equal(3, store.HighWater());
        Assert.True(SlotActivation.IsOn(Root));

        foreach (var name in new[] { "active-slot.json", "slot-generation.json", "slot-activation.json" })
        {
            var added = Frozen[name]!.DeepClone();
            added["Layout"] = "bridge";
            Write(name, added);
        }
        Assert.Throws<JsonException>(() => store.Generation());
        Assert.Throws<InvalidDataException>(() => store.HighWater());
        Assert.False(SlotActivation.IsOn(Root));
    }

    // A launch consumes a kept verification in the frozen format rather than redoing the full one, and an added member sends it back
    // to the full verification. A same-length change to the package shows which ran: only the full verification sees it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_launch_takes_a_frozen_format_verification_and_redoes_one_with_an_added_member(bool added)
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        var kept = Path.Combine(Root, target.Slot.RelativePath) + ".verified.json";
        // The frozen receipt's members, in its order, carrying this slot's values.
        static JsonNode? Fill(JsonNode? frozen, JsonNode? mine) => frozen is JsonObject o
            ? new JsonObject(o.Select(m => KeyValuePair.Create(m.Key, Fill(m.Value, mine![m.Key] ?? throw new InvalidDataException(m.Key)))))
            : mine?.DeepClone();
        var receipt = Fill(Frozen["slot.verified.json"], JsonNode.Parse(File.ReadAllText(kept)))!;
        if (added) { receipt["Layout"] = "bridge"; }
        File.WriteAllText(kept, receipt.ToJsonString());
        var package = Path.Combine(Root, target.Package);
        var bytes = File.ReadAllBytes(package);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(package, bytes);

        if (added) { Assert.ThrowsAny<IOException>(() => SlotEntry.Resolve(Root, "agent-bridge-hostw.exe")); return; }
        using var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe");
        Assert.Equal(target, launch.Target);
    }
    // Every member path with its value kind; array elements share their array's path.
    static IEnumerable<string> Shape(JsonNode? node, string path = "$")
    {
        IEnumerable<string> Walk(JsonNode? n, string p) => n switch
        {
            JsonObject o => o.SelectMany(m => Walk(m.Value, p + "." + m.Key)).Prepend(p + ":object"),
            JsonArray a => a.SelectMany(e => Walk(e, p + "[]")).Prepend(p + ":array"),
            null => [p + ":null"],
            _ => [p + ":" + (n.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? "bool" : n.GetValueKind().ToString().ToLowerInvariant())],
        };
        return Walk(node, path).Distinct().Order(StringComparer.Ordinal);
    }
}
