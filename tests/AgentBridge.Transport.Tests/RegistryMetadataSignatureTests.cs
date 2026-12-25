using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Relay;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #8996 N1: a record that carries R2 metadata signs `sig` over its base (no metadata) and `msig` over the whole, so the
// relay can serve the base to a reader that did not advertise the groups without re-signing it. Readers list their groups in hello.
public sealed class RegistryMetadataSignatureTests
{
    const string Sig = "c2lnbmF0dXJl", Msig = "bXNpZw";

    static string? Check(JsonElement record, params (string Name, string? Value)[] members)
    {
        var o = JsonNode.Parse(record.GetRawText())!.AsObject();
        foreach (var (name, value) in members) { o[name] = value; }
        return RosterFields.Check(JsonSerializer.SerializeToElement(o), "machine", out _, out _, out _);
    }

    static JsonElement Plain() => JsonDocument.Parse(
        """{"v":1,"machine":"machine","epoch":"0123456789abcdef","seq":1,"at":"2026-12-01T20:00:00Z","truncated":false,"sessions":[{"id":"0123456789abcdef","node":"agent_bridge_0123456789abcdef","state":"idle","since":"2026-12-01T20:00:00Z"}]}""").RootElement.Clone();

    [Fact]
    public void Signed_metadata_needs_msig_and_msig_needs_signed_metadata()
    {
        foreach (var record in new[] { RegistryRoleMetadataTests.Record(), RegistryMachineMetadataTests.Record(RegistryMachineMetadataTests.Machine) })
        {
            Assert.Null(Check(record, ("sig", Sig), ("msig", Msig)));
            Assert.Equal("bad-record", Check(record, ("sig", Sig)));
            Assert.Equal("bad-record", Check(record, ("msig", Msig)));
            Assert.Equal("bad-record", Check(record, ("sig", Sig), ("msig", "not base64url!")));
            Assert.Equal("bad-record", Check(record, ("sig", Sig), ("msig", new string('A', 257))));
            // Unsigned metadata stays admissible: no reader verifies it, so the base needs no signature of its own.
            Assert.Null(Check(record));
        }
        Assert.Null(Check(Plain(), ("sig", Sig)));
        Assert.Equal("bad-record", Check(Plain(), ("sig", Sig), ("msig", Msig)));
        Assert.Equal("bad-record", Check(Plain(), ("msig", Msig)));
    }

    [Theory]
    [InlineData("""{"registry":{"metadata":["name","displayRole","machine"]}}""", "displayRole,machine,name")]
    [InlineData("""{"registry":{"metadata":["usage","future"]}}""", "usage")]
    [InlineData("""{"registry":{"metadata":[]}}""", "")]
    [InlineData("""{"registry":{"stale":true}}""", "")]
    [InlineData("""{"registry":{"metadata":["name","name"]}}""", "")]
    [InlineData("""{"registry":{"metadata":["name",1]}}""", "")]
    [InlineData("""{"registry":{"metadata":"name"}}""", "")]
    [InlineData("""{"registry":{"metadata":["name"],"metadata":["usage"]}}""", "")]
    [InlineData("""{"registry":{"metadata":["name"]},"registry":{"metadata":["name"]}}""", "")]
    [InlineData("""{"registry":{"metadata":["a","b","c","d","e","f","g","h","i","j","k","l","m","n","o","p","name"]}}""", "")]
    [InlineData("""{"registry":{"metadata":["a","b","c","d","e","f","g","h","i","j","k","l","m","n","o","name"]}}""", "name")]
    public void Reader_metadata_groups_parse_strictly_and_ignore_unknown_names(string hello, string expected)
    {
        using var doc = JsonDocument.Parse(hello);
        Assert.Equal(expected, string.Join(",", RosterFields.ReaderMetadataGroups(doc.RootElement).Order(StringComparer.Ordinal)));
    }
}
