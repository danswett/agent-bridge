using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

// #8996 N2: the relay serves a record carrying metadata whole only to a reader that advertised every group it carries; any
// other reader gets its signed base, on a read and on the stream, and is never refused update-needed because of metadata.
public sealed class RegistryMetadataProjectionTests
{
    // `sig` and `msig` are opaque to the relay; FleetMetadataSignatureTests proves `sig` verifies over the base.
    public static JsonObject Signed(string machine, long seq)
    {
        var record = RegistryMetadataStreamTests.Full(seq);
        record["machine"] = machine;
        record["sig"] = "c2lnbmF0dXJl";
        record[RosterMetadataSignature.Member] = "bXNpZw";
        return record;
    }

    // What a pre-R2 reader parses strictly: no member it does not know, and the record still passes ingress unchanged.
    internal static void Base(JsonObject put, JsonElement served)
    {
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(RosterMetadataSignature.Base(JsonSerializer.SerializeToElement(put)).GetRawText()),
            JsonNode.Parse(served.GetRawText())), served.GetRawText());
        Assert.False(served.TryGetProperty(RosterMetadataSignature.Member, out _));
        Assert.False(RosterMetadataSignature.Carries(served));
        Assert.Equal(put["sig"]!.GetValue<string>(), served.GetProperty("sig").GetString());
        Assert.Null(RosterFields.Check(served, put["machine"]!.GetValue<string>(), out _, out _, out _));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Only_a_reader_that_advertised_every_carried_group_gets_the_whole_record()
    {
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        await using var host = await relay.ConnectAsync(token, "publisher", "host");
        Assert.Contains(RegistryStreamProtocol.MetadataProjectionCapability, host.Relay.Capabilities);
        await using var old = await relay.ConnectAsync(token, "old", "app");
        await using var partial = await relay.ConnectAsync(token, "partial", "app", registryMetadata: ["machine", "name", "displayRole", "lifecycle"]);
        await using var whole = await relay.ConnectAsync(token, "whole", "app", registryMetadata: [.. RosterMetadataSignature.Groups, "future"]);
        var readers = new[] { old, partial, whole };
        foreach (var r in readers) { r.Relay.StartRegistryStream(); }
        foreach (var r in readers) { await Wait.UntilAsync(() => r.Relay.RegistrySnapshot is not null, "baseline before the put"); }

        foreach (var seq in new[] { 1L, 2L })
        {
            var put = Signed(host.Id, seq);
            await host.Relay.RegistryPutAsync(JsonSerializer.SerializeToElement(put));
            foreach (var r in readers)
            {
                await Wait.UntilAsync(() => r.Relay.RegistrySnapshot?.Frames.FirstOrDefault(f => f.GetProperty("machine").GetString() == host.Id)
                    is { ValueKind: JsonValueKind.Object } f && f.TryGetProperty("record", out var rec) && rec.ValueKind == JsonValueKind.Object && rec.GetProperty("seq").GetInt64() == seq, $"seq {seq} streamed");
                var streamed = r.Relay.RegistrySnapshot!.Frames.Single(f => f.GetProperty("machine").GetString() == host.Id).GetProperty("record");
                var read = Assert.Single(await r.Relay.RegistryGetAsync(), f => f.GetProperty("machine").GetString() == host.Id).GetProperty("record");
                foreach (var served in new[] { streamed, read })
                {
                    if (r == whole) { Assert.True(JsonNode.DeepEquals(put, JsonNode.Parse(served.GetRawText())), served.GetRawText()); }
                    else { Base(put, served); }
                }
            }
        }
        foreach (var r in readers)
        {
            Assert.Null(r.Relay.RegistryStreamError);
            Assert.False(r.Relay.Completion.IsCompleted);
        }
    }

    [Theory]
    [InlineData("""{"v":1,"sessions":[{"id":"a"}]}""", "", false)]
    [InlineData("""{"v":1,"machineMetadata":{},"sessions":[]}""", "", true)]
    [InlineData("""{"v":1,"machineMetadata":{},"sessions":[]}""", "machine", false)]
    [InlineData("""{"v":1,"sessions":[{"id":"a","metadata":{"o":[],"name":[0,{}]}},{"id":"b","metadata":{"o":[],"usage":[0,{}]}}]}""", "name", true)]
    [InlineData("""{"v":1,"sessions":[{"id":"a","metadata":{"o":[],"name":[0,{}]}},{"id":"b","metadata":{"o":[],"usage":[0,{}]}}]}""", "name,usage", false)]
    [InlineData("""{"v":1,"sessions":[{"id":"a","metadata":{"o":[],"future":[0,{}]}}]}""", "name,usage", true)]
    [InlineData("""{"v":1,"sessions":[{"id":"a","metadata":[]}]}""", "name", true)]
    public void A_record_is_served_whole_only_when_the_reader_took_every_group_it_carries(string record, string groups, bool projected)
    {
        var served = RosterMetadataSignature.Project(record, groups.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal));
        if (projected) { Assert.False(RosterMetadataSignature.Carries(JsonDocument.Parse(served).RootElement)); }
        else { Assert.Equal(record, served); }
    }
}
